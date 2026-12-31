using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Hashing;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

internal sealed class GetSavedDialogsHandler(
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IMessageAppService messageAppService,
    IGetHistoryConverterService getHistoryConverterService,
    IChannelAppService channelAppService,
    IDraftConverterService draftConverterService,
    ISavedDialogAppService savedDialogAppService,
    IMongoDatabase mongoDatabase) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetSavedDialogs, MyTelegram.Schema.Messages.ISavedDialogs>
{
    protected override async Task<MyTelegram.Schema.Messages.ISavedDialogs> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestGetSavedDialogs obj)
    {
        if (obj.ParentPeer != null)
        {
            await accessHashHelper.CheckAccessHashAsync(input, obj.ParentPeer);
            var monoforumPeer = peerHelper.GetPeer(obj.ParentPeer, input.UserId);
            var monoforumReadModel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(monoforumPeer.PeerId));
            if (monoforumReadModel == null || !monoforumReadModel.IsMonoforum)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }

            // Every monoforum topic is a private conversation between one user and the channel. Only a
            // manager of the broadcast side may list them all; anyone else sees just their own topic,
            // otherwise this enumerates every DM in the monoforum to any caller.
            var canManage = await MonoforumAccessHelper.CanManageAllTopicsAsync(
                monoforumReadModel!, input.UserId, channelAppService);
            var scopeToSelf = canManage ? null : new Peer(PeerType.User, input.UserId);

            var limit = obj.Limit > 0 ? obj.Limit : 20;
            var historyLimit = Math.Clamp(limit * 50, limit, 2000);
            var history = await messageAppService.GetHistoryAsync(new GetHistoryInput
            {
                SavedPeerId = scopeToSelf,
                OwnerPeerId = monoforumPeer.PeerId,
                SelfUserId = input.UserId,
                AddOffset = 0,
                Limit = historyLimit,
                MaxId = obj.OffsetId,
                OffsetId = obj.OffsetId,
                Peer = monoforumPeer
            });

            var topMessages = history.MessageList
                .Where(m => m.SavedPeerId != null)
                .GroupBy(m => $"{m.SavedPeerId!.PeerType}:{m.SavedPeerId.PeerId}")
                .Select(g => g.OrderByDescending(m => m.MessageId).First())
                .OrderByDescending(m => m.MessageId)
                .ToList();

            var totalCount = topMessages.Count;
            var page = topMessages.Take(limit).ToList();
            if (obj.Hash != 0 && obj.Hash == CalculateMonoforumHash(page))
            {
                return new TSavedDialogsNotModified { Count = totalCount };
            }

            history.MessageList = page;
            var converted = await getHistoryConverterService.ToMessagesResponseAsync(input, history);
            var (messageList, chatList, userList) = ExtractMessages(converted);
            var stateMap = await MonoForumTopicStateHelper.GetStatesAsync(
                mongoDatabase,
                monoforumPeer.PeerId,
                input.UserId,
                page.Select(p => p.SavedPeerId!));
            var messageCollection = mongoDatabase.GetCollection<BsonDocument>("eventflow-messagereadmodel");

            // A monoforum topic keeps its own draft, keyed by the monoforum_peer_id the client sends in
            // messages.saveDraft. See https://corefork.telegram.org/api/drafts
            var topicDrafts = await MonoForumDraftHelper.GetTopicDraftsAsync(queryProcessor,
                draftConverterService, input.UserId, monoforumPeer.PeerId, input.Layer);

            var monoDialogs = new List<ISavedDialog>();
            foreach (var m in page)
            {
                var state = stateMap.GetValueOrDefault(MonoForumTopicStateHelper.BuildId(monoforumPeer.PeerId, input.UserId, m.SavedPeerId!));
                var readInboxMaxId = MonoForumTopicStateHelper.GetReadInboxMaxId(state);
                var unreadCount = (int)await messageCollection.CountDocumentsAsync(
                    Builders<BsonDocument>.Filter.And(
                        Builders<BsonDocument>.Filter.Eq("OwnerPeerId", monoforumPeer.PeerId),
                        Builders<BsonDocument>.Filter.Eq("SavedPeerId.PeerType", (int)m.SavedPeerId!.PeerType),
                        Builders<BsonDocument>.Filter.Eq("SavedPeerId.PeerId", m.SavedPeerId.PeerId),
                        Builders<BsonDocument>.Filter.Gt("MessageId", readInboxMaxId),
                        Builders<BsonDocument>.Filter.Ne("SenderUserId", input.UserId)));

                monoDialogs.Add(new TMonoForumDialog
                {
                    Peer = ToSchemaPeer(m.SavedPeerId!),
                    TopMessage = m.MessageId,
                    ReadInboxMaxId = readInboxMaxId,
                    ReadOutboxMaxId = MonoForumTopicStateHelper.GetReadOutboxMaxId(state),
                    UnreadCount = unreadCount,
                    UnreadReactionsCount = 0,
                    UnreadMark = MonoForumTopicStateHelper.GetUnreadMark(state),
                    Draft = topicDrafts.GetValueOrDefault(m.SavedPeerId!.PeerId)
                });
            }

            if (totalCount > page.Count)
            {
                return new TSavedDialogsSlice
                {
                    Count = totalCount,
                    Dialogs = [.. monoDialogs],
                    Messages = [.. messageList],
                    Chats = [.. chatList],
                    Users = [.. userList]
                };
            }

            return new TSavedDialogs
            {
                Dialogs = [.. monoDialogs],
                Messages = [.. messageList],
                Chats = [.. chatList],
                Users = [.. userList]
            };
        }

        // Saved Messages subdialogs (parent_peer == null).
        if (obj.OffsetPeer is not TInputPeerEmpty)
        {
            await accessHashHelper.CheckAccessHashAsync(input, obj.OffsetPeer);
        }

        var offsetPeer = obj.OffsetPeer is TInputPeerEmpty
            ? null
            : peerHelper.GetPeer(obj.OffsetPeer, input.UserId);

        var pageResult = await savedDialogAppService.GetSavedDialogsPageAsync(
            input.UserId,
            obj.ExcludePinned,
            obj.OffsetDate,
            obj.OffsetId,
            offsetPeer,
            obj.Limit);

        if (obj.Hash != 0 && obj.Hash == savedDialogAppService.ComputeSavedDialogsHash(pageResult.Dialogs))
        {
            return new TSavedDialogsNotModified { Count = pageResult.TotalCount };
        }

        return await BuildSavedDialogsResponseAsync(
            input,
            pageResult.Dialogs,
            pageResult.TotalCount,
            pageResult.HasMore,
            queryProcessor,
            messageAppService,
            getHistoryConverterService);
    }

    internal static async Task<MyTelegram.Schema.Messages.ISavedDialogs> BuildSavedDialogsResponseAsync(
        IRequestInput input,
        IReadOnlyList<SavedDialogSummary> dialogs,
        int totalCount,
        bool asSlice,
        IQueryProcessor queryProcessor,
        IMessageAppService messageAppService,
        IGetHistoryConverterService getHistoryConverterService)
    {
        if (dialogs.Count == 0)
        {
            return new TSavedDialogs
            {
                Dialogs = [],
                Messages = new TVector<IMessage>(),
                Chats = new TVector<IChat>(),
                Users = new TVector<IUser>()
            };
        }

        var topMessageIds = dialogs.Select(d => d.TopMessageId).Distinct().ToList();
        var loaded = await queryProcessor.ProcessAsync(new GetMessagesQuery(
            input.UserId,
            MessageType.Unknown,
            null,
            topMessageIds,
            0,
            topMessageIds.Count,
            null,
            null,
            input.UserId,
            0));

        var byId = loaded.ToDictionary(m => m.MessageId);
        var orderedMessages = new List<IMessageReadModel>(dialogs.Count);
        var validDialogs = new List<ISavedDialog>(dialogs.Count);
        var extraUserIds = new HashSet<long> { input.UserId };
        var extraChannelIds = new HashSet<long>();

        foreach (var d in dialogs)
        {
            if (!byId.TryGetValue(d.TopMessageId, out var msg))
            {
                continue;
            }

            orderedMessages.Add(msg);
            validDialogs.Add(new TSavedDialog
            {
                Pinned = d.Pinned,
                Peer = ToSchemaPeer(d.Peer),
                TopMessage = d.TopMessageId
            });

            if (d.Peer.PeerType == PeerType.Channel)
            {
                extraChannelIds.Add(d.Peer.PeerId);
            }
            else if (d.Peer.PeerType is PeerType.User or PeerType.Self)
            {
                extraUserIds.Add(d.Peer.PeerId);
            }
        }

        var output = await messageAppService.BuildMessageOutputAsync(
            input.UserId,
            orderedMessages,
            orderedMessages.Count + 1,
            extraUserIds,
            extraChannelIds,
            hasMoreData: false);

        var converted = await getHistoryConverterService.ToMessagesResponseAsync(input, output);
        var (messageList, chatList, userList) = ExtractMessages(converted);

        if (asSlice)
        {
            return new TSavedDialogsSlice
            {
                Count = totalCount,
                Dialogs = [.. validDialogs],
                Messages = [.. messageList],
                Chats = [.. chatList],
                Users = [.. userList]
            };
        }

        return new TSavedDialogs
        {
            Dialogs = [.. validDialogs],
            Messages = [.. messageList],
            Chats = [.. chatList],
            Users = [.. userList]
        };
    }

    internal static (List<IMessage> Messages, List<IChat> Chats, List<IUser> Users) ExtractMessages(MyTelegram.Schema.Messages.IMessages converted)
    {
        return converted switch
        {
            TMessages tm => (tm.Messages.ToList(), tm.Chats.ToList(), tm.Users.ToList()),
            TMessagesSlice tms => (tms.Messages.ToList(), tms.Chats.ToList(), tms.Users.ToList()),
            TChannelMessages tcm => (tcm.Messages.ToList(), tcm.Chats.ToList(), tcm.Users.ToList()),
            _ => ([], [], [])
        };
    }

    internal static IPeer ToSchemaPeer(Peer peer)
    {
        return peer.PeerType switch
        {
            PeerType.Channel => new TPeerChannel { ChannelId = peer.PeerId },
            PeerType.Chat => new TPeerChat { ChatId = peer.PeerId },
            _ => new TPeerUser { UserId = peer.PeerId }
        };
    }

    internal static long CalculateMonoforumHash(IReadOnlyCollection<IMessageReadModel> topMessages)
    {
        var acc = 0UL;
        foreach (var message in topMessages)
        {
            if (message.SavedPeerId == null)
            {
                return 0;
            }

            acc = VectorHashHelper.Mix(acc, 0L);
            acc = VectorHashHelper.Mix(acc, Math.Abs(message.SavedPeerId.PeerId));
            acc = VectorHashHelper.Mix(acc, message.MessageId);
            acc = VectorHashHelper.Mix(acc, message.EditDate ?? message.Date);
        }

        return (long)acc;
    }
}
