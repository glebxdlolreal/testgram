using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.PaidMedia;
using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Services.Scheduled;

/// <inheritdoc />
public class ScheduledMessageDispatcher(
    IScheduledMessageStore store,
    IMessageAppService messageAppService,
    IIdGenerator idGenerator,
    IObjectMessageSender objectMessageSender,
    IPaidMediaService paidMediaService,
    IMongoDatabase mongoDatabase,
    ILogger<ScheduledMessageDispatcher> logger,
    IBlockCacheAppService? blockCacheAppService = null)
    : IScheduledMessageDispatcher, ITransientDependency
{
    public async Task<IUpdates> FlushAsync(IReadOnlyList<ScheduledMessageDocument> documents,
        RequestInfo? requestInfo = null)
    {
        var updates = new TVector<IUpdate>();
        if (documents.Count == 0)
        {
            return BuildUpdates(updates);
        }

        var sentMessageIds = new Dictionary<string, int>();
        var droppedBlockedIds = new HashSet<string>(StringComparer.Ordinal);

        // An album has to stay one send call, so the grouped messages keep their grouped_id semantics.
        foreach (var group in documents.GroupBy(p => new { p.SenderUserId, p.PeerId, p.PeerType, p.Item.GroupId }))
        {
            var groupDocuments = group.ToList();
            var groupToPeer = groupDocuments[0].Item.ToPeer;
            if (groupToPeer.PeerType == PeerType.User &&
                groupToPeer.PeerId != group.Key.SenderUserId &&
                blockCacheAppService != null)
            {
                var blockedByRecipient = await blockCacheAppService.IsBlockedAsync(groupToPeer.PeerId, group.Key.SenderUserId);
                var blockedBySender = !blockedByRecipient &&
                                      await blockCacheAppService.IsBlockedAsync(group.Key.SenderUserId, groupToPeer.PeerId);
                if (blockedByRecipient || blockedBySender)
                {
                    if (requestInfo != null)
                    {
                        if (blockedByRecipient)
                        {
                            RpcErrors.RpcErrors403.UserIsBlocked.ThrowRpcError();
                        }

                        RpcErrors.RpcErrors400.YouBlockedUser.ThrowRpcError();
                    }

                    // Background timer flush: drop without delivering past the blocklist so the
                    // scheduled entry does not retry forever.
                    foreach (var doc in groupDocuments)
                    {
                        droppedBlockedIds.Add(doc.Id);
                    }

                    continue;
                }
            }

            var groupRequestInfo = BuildRequestInfo(groupDocuments[0], requestInfo);
            var inputs = new List<SendMessageInput>();

            foreach (var document in groupDocuments)
            {
                // The id inside the queue comes from the same per peer sequence as real message ids, but a
                // message that is actually sent needs a fresh one so it lands at the end of the history.
                var messageId = document.PreallocatedMessageId
                                ?? await idGenerator.NextIdAsync(IdType.MessageId, document.OwnerPeerId);
                sentMessageIds[document.Id] = messageId;
                inputs.Add(store.BuildSendInput(document, groupRequestInfo, messageId, groupDocuments.Count));
            }

            await messageAppService.SendMessageAsync(inputs);

            // Start the stars_suggested_post_age_min escrow clock now that the scheduled paid
            // suggested post has actually been published on the broadcast channel.
            var publishedNow = DateTime.UtcNow.ToTimestamp();
            foreach (var document in groupDocuments)
            {
                if (document.Item.PaidSuggestedPostStars || document.Item.PaidSuggestedPostTon)
                {
                    await MarkSuggestedPostPublishedAsync(document, sentMessageIds[document.Id], publishedNow);
                }
            }
        }

        foreach (var peerGroup in documents.GroupBy(p => new { p.SenderUserId, p.PeerId, p.PeerType }))
        {
            var peerDocuments = peerGroup.ToList();
            var peer = peerDocuments[0].Item.ToPeer;

            var sentIdsForPeer = peerDocuments
                .Where(p => sentMessageIds.ContainsKey(p.Id))
                .Select(p => sentMessageIds[p.Id])
                .ToList();
            var deleteUpdates = store.BuildDeleteScheduledUpdates(peer,
                peerDocuments.Select(p => p.ScheduledMessageId).ToList(),
                sentIdsForPeer.Count > 0 ? sentIdsForPeer : null);

            foreach (var update in deleteUpdates.Updates)
            {
                updates.Add(update);
            }

            await store.DeleteAsync(peerDocuments.Select(p => p.Id));

            // The queue may be shared (broadcast channel), so every admin that can see it is told the
            // post left the queue; the session that asked for the flush gets it as the rpc result.
            var audience = await store.GetQueueAudienceAsync(peer, peerGroup.Key.SenderUserId);
            foreach (var userId in audience)
            {
                await objectMessageSender.PushMessageToPeerAsync(new Peer(PeerType.User, userId), deleteUpdates,
                    excludeAuthKeyId: userId == requestInfo?.UserId ? requestInfo.AuthKeyId : null);
            }

            var repeated = await RescheduleRepeatingAsync(peerDocuments.Where(p => !droppedBlockedIds.Contains(p.Id)).ToList());
            if (repeated.Count > 0)
            {
                var newScheduledUpdates = store.BuildNewScheduledUpdates(repeated, peerGroup.Key.SenderUserId,
                    peerDocuments[0].Layer);
                foreach (var userId in audience)
                {
                    await objectMessageSender.PushMessageToPeerAsync(new Peer(PeerType.User, userId),
                        newScheduledUpdates);
                }
            }
        }

        return BuildUpdates(updates);
    }

    /// <summary>
    /// A repeating message is put back into the queue right after it was sent, "as if we had re-invoked
    /// sendMessage with a schedule_date equal to the current time plus schedule_repeat_period".
    /// </summary>
    private async Task<List<ScheduledMessageDocument>> RescheduleRepeatingAsync(
        IReadOnlyList<ScheduledMessageDocument> documents)
    {
        var repeated = new List<ScheduledMessageDocument>();
        foreach (var document in documents)
        {
            if (!document.RepeatPeriod.HasValue)
            {
                continue;
            }

            var scheduledMessageId = await idGenerator.NextIdAsync(IdType.MessageId, document.OwnerPeerId);
            var randomId = Random.Shared.NextInt64();
            int? nextPreallocatedMessageId = null;
            var nextItem = document.Item with { RandomId = randomId };
            if (document.Item.Media is TMessageMediaPaidMedia)
            {
                var sourcePaidMsgId = document.PreallocatedMessageId ?? document.Item.MessageId;
                var newPaidMsgId = await idGenerator.NextIdAsync(IdType.MessageId, document.OwnerPeerId);
                var cloned = await paidMediaService.CloneForRepeatAsync(document.OwnerPeerId, sourcePaidMsgId, newPaidMsgId);
                if (cloned != null)
                {
                    nextPreallocatedMessageId = newPaidMsgId;
                    nextItem = nextItem with { MessageId = newPaidMsgId };
                }
            }

            var next = new ScheduledMessageDocument
            {
                Id = ScheduledMessageStore.BuildDocumentId(document.OwnerPeerId, scheduledMessageId),
                ScheduledMessageId = scheduledMessageId,
                OwnerPeerId = document.OwnerPeerId,
                SenderUserId = document.SenderUserId,
                PeerId = document.PeerId,
                PeerType = document.PeerType,
                ScheduleDate = DateTime.UtcNow.ToTimestamp() + document.RepeatPeriod.Value,
                RepeatPeriod = document.RepeatPeriod,
                PreallocatedMessageId = nextPreallocatedMessageId,
                Item = nextItem,
                Layer = document.Layer,
                RandomId = randomId,
                CreatedAt = DateTime.UtcNow
            };

            await store.ReplaceAsync(next);
            repeated.Add(next);

            logger.LogInformation(
                "Repeating scheduled message {ScheduledMessageId} re-queued for user {UserId} at {Date}",
                next.ScheduledMessageId, next.SenderUserId, next.ScheduleDate);
        }

        return repeated;
    }

    private static RequestInfo BuildRequestInfo(ScheduledMessageDocument document, RequestInfo? requestInfo)
    {
        // ReqMsgId is dropped: the rpc result of the triggering request is produced by the caller, the
        // send pipeline must not answer it a second time.
        if (requestInfo != null)
        {
            return requestInfo with { ReqMsgId = 0 };
        }

        return new RequestInfo(
            ConnectionId: "scheduled",
            SessionId: 0,
            ReqMsgId: 0,
            UserId: document.SenderUserId,
            AccessHashKeyId: 0,
            AuthKeyId: 0,
            PermAuthKeyId: 0,
            RequestId: Guid.NewGuid(),
            Layer: document.Layer,
            Date: DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    private async Task MarkSuggestedPostPublishedAsync(
        ScheduledMessageDocument document,
        int publishedChannelMsgId,
        int publishedAt)
    {
        try
        {
            var col = mongoDatabase.GetCollection<SuggestedPostSettlementDocument>(
                SuggestedPostRefundHelper.SettlementsCollection);
            var b = Builders<SuggestedPostSettlementDocument>.Filter;
            var filter = b.Eq(x => x.Status, SuggestedPostSettlementDocument.StatusScheduled) &
                         b.Eq(x => x.BroadcastChannelId, document.PeerId) &
                         b.Eq(x => x.ScheduledChannelMsgId, (int?)document.ScheduledMessageId);

            var settlement = await col.Find(filter).FirstOrDefaultAsync();
            if (settlement == null)
            {
                return;
            }

            var ageMin = settlement.AgeMinSeconds > 0 ? settlement.AgeMinSeconds : SuggestedPostHelper.AgeMinSeconds;
            await col.UpdateOneAsync(
                b.Eq(x => x.Id, settlement.Id) & b.Eq(x => x.Status, SuggestedPostSettlementDocument.StatusScheduled),
                Builders<SuggestedPostSettlementDocument>.Update
                    .Set(x => x.Status, SuggestedPostSettlementDocument.StatusPublished)
                    .Set(x => x.PublishedChannelMsgId, publishedChannelMsgId)
                    .Set(x => x.PublishedAt, publishedAt)
                    .Set(x => x.SettleAt, publishedAt + ageMin));
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Failed to transition scheduled suggested post settlement for channel {ChannelId} scheduledMsgId {ScheduledMsgId}",
                document.PeerId, document.ScheduledMessageId);
        }
    }

    private static IUpdates BuildUpdates(TVector<IUpdate> updates)
    {
        return new TUpdates
        {
            Updates = updates,
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp()
        };
    }
}
