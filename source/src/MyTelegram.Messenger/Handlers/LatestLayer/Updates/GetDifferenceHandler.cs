using MongoDB.Driver;
using MyTelegram.Messenger.Services.SecretChat;
using MyTelegram.Schema.Updates;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Updates;

/// <summary>
/// Get new <a href="https://corefork.telegram.org/api/updates">updates</a>.
/// Possible errors
/// Code Type Description
/// 400 CDN_METHOD_INVALID You can't call this method in a CDN DC.
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 403 CHAT_WRITE_FORBIDDEN You can't write in this chat.
/// 400 DATE_EMPTY Date empty.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PERSISTENT_TIMESTAMP_EMPTY Persistent timestamp empty.
/// 400 PERSISTENT_TIMESTAMP_INVALID Persistent timestamp invalid.
/// 500 RANDOM_ID_DUPLICATE You provided a random ID that was already used.
/// 400 USERNAME_INVALID The provided username is not valid.
/// 400 USER_NOT_PARTICIPANT You're not a member of this supergroup/channel.
/// <para><c>See <a href="https://corefork.telegram.org/method/updates.getDifference"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class GetDifferenceHandler(
    MyTelegram.Messenger.Services.Bots.IBotQtsCounter botQtsCounter,
    IMessageAppService messageAppService,
    IPtsHelper ptsHelper,
    IQueryProcessor queryProcessor,
    IAckCacheService ackCacheService,
    IDifferenceConverterService differenceConverterService,
    ISecretChatMessageStore secretChatMessageStore,
    IChannelAppService? channelAppService = null,
    ICommandBus? commandBus = null,
    IMongoDatabase? mongoDatabase = null,
    IChatConverterService? chatConverterService = null)
    : RpcResultObjectHandler<RequestGetDifference, IDifference>
{
    protected override async Task<IDifference> HandleCoreAsync(IRequestInput input, RequestGetDifference obj)
    {
        var userId = input.UserId;
        if (userId == 0)
        {
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
        }

        var ptsReadModel = await queryProcessor.ProcessAsync(new GetPtsByPeerIdQuery(userId));
        var clientPts = Math.Max(0, obj.Pts);
        const int limit = MyTelegramConsts.DefaultPtsTotalLimit;
        var ptsLimit = PageLimit(obj.PtsLimit);
        var qtsLimit = PageLimit(obj.QtsLimit);
        var boxPts = ptsReadModel?.Pts ?? MyTelegramConsts.PtsInitId;
        if (mongoDatabase != null) boxPts = await PublishedUpdates.HighestAsync(mongoDatabase, userId, false, boxPts);
        if (NeedsReset(input.DeviceType, boxPts, clientPts, obj.PtsTotalLimit))
            return new TDifferenceTooLong { Pts = boxPts };

        var device = await queryProcessor.ProcessAsync(new GetPtsByPermAuthKeyIdQuery(userId, input.PermAuthKeyId));
        var globalSeqNo = device?.GlobalSeqNo ?? ptsReadModel?.GlobalSeqNo ?? 0;
        var checkpoints = mongoDatabase != null && input.PermAuthKeyId != 0
            ? new DifferenceCheckpoint(mongoDatabase, userId, input.PermAuthKeyId) : null;
        if (checkpoints != null)
            globalSeqNo = await checkpoints.ResumeAsync(obj, globalSeqNo);

        var joined = await queryProcessor.ProcessAsync(new GetChannelIdListByMemberUserIdQuery(userId));
        var rows = await queryProcessor.ProcessAsync(new GetUpdatesQuery(userId, userId, clientPts, obj.Date,
            ptsLimit + 1, input.PermAuthKeyId));
        var updatesReadModels = rows.Take(ptsLimit).ToList();
        var messageIds = updatesReadModels.Where(p => p.UpdatesType == UpdatesType.NewMessages)
            .Select(p => p.MessageId ?? 0).ToList();

        // Merge before trimming. The two sources share one continuation, so neither can skip
        // an earlier event in the other source or return an event beyond that continuation.
        IReadOnlyCollection<IUpdatesReadModel> unsequenced = input.PermAuthKeyId == 0 ? [] :
            await queryProcessor.ProcessAsync(new GetUpdatesByGlobalSeqNoQuery(userId, input.PermAuthKeyId,
                globalSeqNo, limit + 1, obj.Qts, BotOnly: false));
        var channels = await queryProcessor.ProcessAsync(new GetChannelUpdatesByGlobalSeqNoQuery(
            joined.ToList(), globalSeqNo, limit + 1, userId, input.PermAuthKeyId));
        var merged = channels.Select(row => (row, channel: true))
            .Concat(unsequenced.Select(row => (row, channel: false)))
            .OrderBy(x => x.row.GlobalSeqNo).Take(limit + 1).ToList();
        var page = merged.Take(limit).ToList();
        var channelUpdatesReadModels = page.Where(x => x.channel).Select(x => x.row).ToList();
        var refresh = new HashSet<long>();
        if (mongoDatabase != null && channelUpdatesReadModels.Count != 0)
        {
            var ids = channelUpdatesReadModels.Select(r => r.OwnerPeerId).Distinct().ToList();
            // Global recovery has no per-topic or bot privacy projection. Ask those clients to
            // use the channel RPC, which also respects pending publication fences.
            var memberships = await queryProcessor.ProcessAsync(new GetChannelMemberListByChannelIdListQuery(userId, ids));
            var ordinary = memberships.Where(m => !m.Kicked && !m.Left && !m.IsBot).Select(m => m.ChannelId).ToHashSet();
            var visible = await queryProcessor.ProcessAsync(new GetChannelByChannelIdListQuery(ids));
            ordinary.IntersectWith(visible.Where(c => !c.IsMonoforum).Select(c => c.ChannelId));
            var pending = await mongoDatabase.GetCollection<MongoDB.Bson.BsonDocument>(Services.Pts.DurableChannelPtsAllocator.CounterCollection)
                .Find(new MongoDB.Bson.BsonDocument { { "_id", new MongoDB.Bson.BsonDocument("$in", new MongoDB.Bson.BsonArray(ids)) },
                    { "Publication", new MongoDB.Bson.BsonDocument("$exists", true) } }).ToListAsync();
            ordinary.ExceptWith(pending.Select(row => row["_id"].ToInt64()));
            refresh.UnionWith(ids.Except(ordinary));
            channelUpdatesReadModels.RemoveAll(r => refresh.Contains(r.OwnerPeerId));
        }
        var userUpdates = page.Where(x => !x.channel).Select(x => x.row).ToList();
        var maxGlobalSeqNo = page.Count == 0 ? globalSeqNo : page[^1].row.GlobalSeqNo;
        var maxDeliveredPts = updatesReadModels.Count == 0 ? clientPts : updatesReadModels[^1].Pts;

        var safeQts = await secretChatMessageStore.GetHighestQtsAsync(userId, input.PermAuthKeyId);
        var encrypted = await secretChatMessageStore.GetForDifferenceAsync(userId, input.PermAuthKeyId,
            obj.Qts, qtsLimit + 1, maxQts: safeQts);
        var encryptedMessages = encrypted.Take(qtsLimit).ToList();
        var encryptedMessagesTruncated = encrypted.Count > qtsLimit;
        var secretChatQts = encryptedMessagesTruncated ? encryptedMessages[^1].Qts : safeQts;
        var botTruncated = false;
        if (await botQtsCounter.GetAsync(userId) > 0)
        {
            var botRows = await queryProcessor.ProcessAsync(new GetUpdatesByGlobalSeqNoQuery(userId,
                input.PermAuthKeyId, 0, qtsLimit + 1, obj.Qts, BotOnly: true));
            botTruncated = botRows.Count > qtsLimit;
            var botPage = botRows.Take(qtsLimit).ToList();
            userUpdates.AddRange(botPage);
            secretChatQts = botPage.LastOrDefault()?.MessageId ?? Math.Max(0, obj.Qts);
        }

        var users = updatesReadModels.SelectMany(p => p.Users ?? []).ToList();
        var chats = updatesReadModels.SelectMany(p => p.Chats ?? []).ToList();
        users.AddRange(channelUpdatesReadModels.SelectMany(p => p.Users ?? []).ToList());
        chats.AddRange(channelUpdatesReadModels.SelectMany(p => p.Chats ?? []).ToList());
        chats.AddRange(channelUpdatesReadModels.Select(p => p.OwnerPeerId));
        chats.AddRange(refresh);
        // Replayed bot updates (business messages and the like) name their users and chats too.
        users.AddRange(userUpdates.SelectMany(p => p.Users ?? []));
        chats.AddRange(userUpdates.SelectMany(p => p.Chats ?? []));
        var dto = await messageAppService.GetChannelDifferenceAsync(new GetDifferenceInput(input.UserId, input.UserId, clientPts, ptsLimit, messageIds, users, chats));
        var allUpdateList = updatesReadModels.Where(p => p.UpdatesType == UpdatesType.Updates).SelectMany(p => p.Updates ?? []).ToList();
        allUpdateList.AddRange(channelUpdatesReadModels.Where(p => p.UpdatesType == UpdatesType.Updates).SelectMany(p => p.Updates ?? []));
        allUpdateList.AddRange(refresh.Select(id => new TUpdateChannelTooLong { ChannelId = id }));
        StoredUpdateNormalizer.RestoreChannelSends(input.UserId, channelUpdatesReadModels, allUpdateList);
        allUpdateList.AddRange(userUpdates.SelectMany(p => p.Updates ?? []));
        allUpdateList = StoredUpdateNormalizer.Normalize(allUpdateList).ToList();
        await StoredReactionUpdates.RefreshAsync(queryProcessor, input.UserId, allUpdateList);
        if (mongoDatabase != null) await StoredUpdateNormalizer.RefreshCraftAsync(mongoDatabase, allUpdateList);

        // Include deleted channels referenced by updateChannel (e.g. from ChannelDeletedEvent) so
        // ChatConverterService emits TChannelForbidden and offline clients purge them cleanly.
        if (channelAppService != null)
        {
            var existingChannelIds = dto.ChannelList.Select(c => c.ChannelId).ToHashSet();
            var missingChannelIds = new HashSet<long>();
            foreach (var update in allUpdateList)
            {
                if (update is TUpdateChannel updateChannel && !existingChannelIds.Contains(updateChannel.ChannelId))
                {
                    missingChannelIds.Add(updateChannel.ChannelId);
                }
            }

            foreach (var chatId in chats)
            {
                if (!existingChannelIds.Contains(chatId))
                {
                    missingChannelIds.Add(chatId);
                }
            }

            if (missingChannelIds.Count > 0)
            {
                List<IChannelReadModel>? augmented = null;
                foreach (var missingChannelId in missingChannelIds)
                {
                    var deletedChannel = await channelAppService.GetAsync((long?)missingChannelId);
                    if (deletedChannel is { IsDeleted: true })
                    {
                        augmented ??= [.. dto.ChannelList];
                        augmented.Add(deletedChannel);
                    }
                }

                if (augmented != null)
                {
                    dto.ChannelList = augmented;
                }
            }
        }

        dto.MessageList = dto.MessageList.OrderBy(p => p.MessageId).ToList();
        var truncated = rows.Count > ptsLimit || merged.Count > limit || botTruncated;
        var r = differenceConverterService.ToDifference(
            input,
            dto,
            ptsReadModel,
            maxDeliveredPts,
            limit,
            allUpdateList,
            [],
            encryptedMessages,
            secretChatQts,
            encryptedMessagesTruncated,
            updatesTruncated: truncated,
            clientPts: clientPts,
            clientQts: obj.Qts);

        var state = r switch
        {
            TDifferenceSlice slice => slice.IntermediateState as TState,
            TDifference difference => difference.State as TState,
            _ => null
        };
        if (state != null)
        {
            state.Pts = Math.Max(MyTelegramConsts.PtsInitId, maxDeliveredPts);
            if (rows.Count > ptsLimit)
                state.Seq = Math.Max(1, state.Seq - Math.Max(0, boxPts - state.Pts));
            if (checkpoints != null && maxGlobalSeqNo > globalSeqNo)
                await checkpoints.RecordAsync(obj, state, globalSeqNo, maxGlobalSeqNo);
        }

        if (page.Count > 0 || updatesReadModels.Count > 0)
        {
            await ackCacheService.AddRpcPtsToCacheAsync(input.ReqMsgId, maxDeliveredPts, maxGlobalSeqNo,
                new Peer(PeerType.User, userId), true);
            var pts = maxDeliveredPts > (device?.Pts ?? 0) ? maxDeliveredPts : 0;
            var seq = maxGlobalSeqNo > globalSeqNo ? maxGlobalSeqNo : 0;
            if (commandBus != null && input.PermAuthKeyId != 0 && (pts > 0 || seq > 0))
            {
                try
                {
                    await commandBus.PublishAsync(new UpdatePtsForAuthKeyIdCommand(
                        PtsId.Create(userId, input.PermAuthKeyId), userId, input.PermAuthKeyId, pts, 0, seq));
                }
                catch (global::EventFlow.Exceptions.OptimisticConcurrencyException)
                {
                    // A parallel request also saved a cursor. The checkpoint remains replayable.
                }
            }
        }
        if (chatConverterService != null)
        {
            var responseChats = r switch
            {
                TDifference difference => difference.Chats,
                TDifferenceSlice slice => slice.Chats,
                _ => new TVector<IChat>()
            };
            await chatConverterService.ApplyChannelDecorationsAsync(input, responseChats);
        }
        return r;
    }

    internal static int PageLimit(int? value) => value is > 0
        ? Math.Min(value.Value, MyTelegramConsts.DefaultPtsTotalLimit) : MyTelegramConsts.DefaultPtsTotalLimit;

    internal static bool NeedsReset(DeviceType device, int remote, int local, int? threshold) =>
        device != DeviceType.Desktop && remote > local &&
        (threshold is >= 0 ? (long)local + threshold.Value < remote :
            local == 0 || remote - local > (remote > 4_000_000 ? 1_000_000 : MyTelegramConsts.DifferenceTooLongPtsGap));
}
