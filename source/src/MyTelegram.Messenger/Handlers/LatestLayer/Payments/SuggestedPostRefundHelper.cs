using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Handles escrow refunds for paid suggested posts when:
/// <list type="bullet">
///   <item>A published post is deleted before <c>stars_suggested_post_age_min</c> seconds have elapsed after publication.</item>
///   <item>A scheduled post is deleted from the broadcast channel's schedule queue before publication.</item>
///   <item>A payer-initiated chargeback/refund occurs (<c>payer_initiated = true</c>).</item>
/// </list>
/// Transitions the settlement atomically from <c>published</c>/<c>scheduled</c> to <c>refunded</c>,
/// returns the full gross amount from escrow to the payer, logs a matching refund ledger row, pushes
/// balance updates, and emits <see cref="TMessageActionSuggestedPostRefund"/> into the monoforum
/// replying to the original suggestion if it has not been deleted.
/// See https://corefork.telegram.org/api/suggested-posts
/// </summary>
public static class SuggestedPostRefundHelper
{
    public const string SettlementsCollection = "suggested_post_settlements";

    /// <summary>
    /// Refunds any unsettled published suggested posts matching <paramref name="broadcastChannelId"/>
    /// and <c>PublishedChannelMsgId</c> in <paramref name="publishedMsgIds"/>.
    /// </summary>
    public static Task<List<SuggestedPostSettlementDocument>> TryRefundOnPublishedDeleteAsync(
        IMongoDatabase db,
        IMessageAppService messageAppService,
        IQueryProcessor queryProcessor,
        long broadcastChannelId,
        IReadOnlyCollection<int> publishedMsgIds,
        long actorUserId,
        bool payerInitiated = false,
        IObjectMessageSender? objectMessageSender = null,
        ILogger? logger = null)
    {
        if (publishedMsgIds.Count == 0)
        {
            return Task.FromResult(new List<SuggestedPostSettlementDocument>());
        }

        var b = Builders<SuggestedPostSettlementDocument>.Filter;
        var filter = b.Eq(x => x.BroadcastChannelId, broadcastChannelId) &
                     b.Or(
                         b.Eq(x => x.Status, SuggestedPostSettlementDocument.StatusPublished) &
                         b.In(x => x.PublishedChannelMsgId, publishedMsgIds.Select(id => (int?)id)),
                         // Backwards-compatibility for pre-escrow documents stored with Status="pending".
                         b.Eq(x => x.Status, SuggestedPostSettlementDocument.StatusLegacyPending) &
                         b.In(x => x.OriginalMsgId, publishedMsgIds));

        return RefundMatchingAsync(db, messageAppService, queryProcessor, filter,
            expectedStatuses: [SuggestedPostSettlementDocument.StatusPublished, SuggestedPostSettlementDocument.StatusLegacyPending],
            actorUserId, payerInitiated, objectMessageSender, logger);
    }

    /// <summary>
    /// Refunds any scheduled suggested posts matching <paramref name="broadcastChannelId"/>
    /// and <c>ScheduledChannelMsgId</c> in <paramref name="scheduledMsgIds"/> that are deleted from
    /// the schedule queue before publication.
    /// </summary>
    public static Task<List<SuggestedPostSettlementDocument>> TryRefundOnScheduledDeleteAsync(
        IMongoDatabase db,
        IMessageAppService messageAppService,
        IQueryProcessor queryProcessor,
        long broadcastChannelId,
        IReadOnlyCollection<int> scheduledMsgIds,
        long actorUserId,
        IObjectMessageSender? objectMessageSender = null,
        ILogger? logger = null)
    {
        if (scheduledMsgIds.Count == 0)
        {
            return Task.FromResult(new List<SuggestedPostSettlementDocument>());
        }

        var b = Builders<SuggestedPostSettlementDocument>.Filter;
        var filter = b.Eq(x => x.BroadcastChannelId, broadcastChannelId) &
                     b.Eq(x => x.Status, SuggestedPostSettlementDocument.StatusScheduled) &
                     b.In(x => x.ScheduledChannelMsgId, scheduledMsgIds.Select(id => (int?)id));

        return RefundMatchingAsync(db, messageAppService, queryProcessor, filter,
            expectedStatuses: [SuggestedPostSettlementDocument.StatusScheduled],
            actorUserId, payerInitiated: false, objectMessageSender, logger);
    }

    /// <summary>
    /// Executes the refund for a single settlement document whose status has already been atomically
    /// claimed (e.g. when the settlement worker detects that the published post was already deleted).
    /// </summary>
    public static async Task RefundClaimedSettlementAsync(
        IMongoDatabase db,
        IMessageAppService messageAppService,
        IQueryProcessor queryProcessor,
        SuggestedPostSettlementDocument doc,
        long actorUserId,
        bool payerInitiated,
        IObjectMessageSender? objectMessageSender = null,
        ILogger? logger = null)
    {
        var grossAmount = doc.EffectiveGrossAmount;
        if (grossAmount <= 0)
        {
            return;
        }

        var isLegacy = doc.Status == SuggestedPostSettlementDocument.StatusLegacyPending;
        if (doc.Currency == ChannelRevenueHelper.TonCurrency)
        {
            if (isLegacy)
            {
                try
                {
                    await ChannelRevenueHelper.DebitAsync(db, doc.BroadcastChannelId,
                        ChannelRevenueHelper.TonCurrency, grossAmount,
                        targetUserId: doc.AuthorUserId, refund: true,
                        title: SuggestedPostHelper.TransactionTitle);
                    if (objectMessageSender != null)
                    {
                        await BalancePushHelper.PushChannelRevenueStatusByLookupAsync(
                            objectMessageSender, db, doc.BroadcastChannelId, ChannelRevenueHelper.TonCurrency);
                    }
                }
                catch (Exception ex)
                {
                    logger?.LogWarning(ex, "Legacy suggested post TON debit skipped for {Id}", doc.Id);
                }
            }

            await TonBalanceHelper.AddBalanceAsync(db, doc.AuthorUserId, grossAmount);
            await TonBalanceHelper.AddTransactionAsync(db, doc.AuthorUserId, grossAmount,
                refund: true,
                peerChannelId: doc.BroadcastChannelId,
                title: SuggestedPostHelper.TransactionTitle,
                paidMessages: 1,
                transactionId: doc.TransactionId);
        }
        else
        {
            if (isLegacy)
            {
                try
                {
                    await ChannelRevenueHelper.DebitAsync(db, doc.BroadcastChannelId,
                        ChannelRevenueHelper.StarsCurrency, grossAmount,
                        targetUserId: doc.AuthorUserId, refund: true,
                        title: SuggestedPostHelper.TransactionTitle);
                    if (objectMessageSender != null)
                    {
                        await BalancePushHelper.PushChannelRevenueStatusByLookupAsync(
                            objectMessageSender, db, doc.BroadcastChannelId, ChannelRevenueHelper.StarsCurrency);
                    }
                }
                catch (Exception ex)
                {
                    logger?.LogWarning(ex, "Legacy suggested post Stars debit skipped for {Id}", doc.Id);
                }
            }

            await StarsBalanceHelper.AddBalanceAsync(db, doc.AuthorUserId, grossAmount);
            await StarsBalanceHelper.AddTransactionAsync(db, doc.AuthorUserId, grossAmount,
                refund: true,
                peerChannelId: doc.BroadcastChannelId,
                title: SuggestedPostHelper.TransactionTitle,
                paidMessages: 1,
                transactionId: doc.TransactionId);
        }

        var col = db.GetCollection<SuggestedPostSettlementDocument>(SettlementsCollection);
        await col.UpdateOneAsync(
            Builders<SuggestedPostSettlementDocument>.Filter.Eq(x => x.Id, doc.Id),
            Builders<SuggestedPostSettlementDocument>.Update.Set(
                x => x.Status, SuggestedPostSettlementDocument.StatusRefunded));

        // Spec: "in reply to the suggestion (if not deleted)".
        IInputReplyTo? replyTo = null;
        var originalSuggestion = await queryProcessor.ProcessAsync(
            new GetMessageByIdQuery(MessageId.Create(doc.MonoforumChannelId, doc.OriginalMsgId).Value));
        if (originalSuggestion != null)
        {
            replyTo = new TInputReplyToMessage { ReplyToMsgId = doc.OriginalMsgId };
        }

        var refundAction = new TMessageActionSuggestedPostRefund { PayerInitiated = payerInitiated };
        var senderId = payerInitiated ? doc.AuthorUserId : (actorUserId > 0 ? actorUserId : doc.PublisherUserId);
        var sendAs = payerInitiated ? null : doc.BroadcastChannelId.ToChannelPeer();

        var sendInput = new SendMessageInput(
            new RequestInfo(
                ConnectionId: string.Empty,
                SessionId: 0,
                ReqMsgId: 0,
                UserId: senderId,
                AccessHashKeyId: 0,
                AuthKeyId: 0,
                PermAuthKeyId: 0,
                RequestId: Guid.NewGuid(),
                Layer: 222,
                Date: DateTime.UtcNow.ToTimestamp(),
                DeviceType: DeviceType.Android),
            senderUserId: senderId,
            toPeer: new Peer(PeerType.Channel, doc.MonoforumChannelId),
            message: string.Empty,
            randomId: Random.Shared.NextInt64(),
            inputReplyTo: replyTo,
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: refundAction,
            sendAs: sendAs,
            savedPeerId: new Peer(PeerType.User, doc.AuthorUserId));
        await messageAppService.SendMessageAsync([sendInput]);

        if (objectMessageSender != null)
        {
            if (doc.Currency == ChannelRevenueHelper.TonCurrency)
            {
                await BalancePushHelper.PushTonBalanceAsync(objectMessageSender, db, doc.AuthorUserId);
            }
            else
            {
                await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, db, doc.AuthorUserId);
            }
        }
    }

    private static async Task<List<SuggestedPostSettlementDocument>> RefundMatchingAsync(
        IMongoDatabase db,
        IMessageAppService messageAppService,
        IQueryProcessor queryProcessor,
        FilterDefinition<SuggestedPostSettlementDocument> filter,
        string[] expectedStatuses,
        long actorUserId,
        bool payerInitiated,
        IObjectMessageSender? objectMessageSender,
        ILogger? logger)
    {
        var col = db.GetCollection<SuggestedPostSettlementDocument>(SettlementsCollection);
        var matches = await col.Find(filter).ToListAsync();
        if (matches.Count == 0)
        {
            return [];
        }

        var refunded = new List<SuggestedPostSettlementDocument>();
        foreach (var candidate in matches)
        {
            try
            {
                // Atomically claim the refund transition so concurrent delete / settlement worker
                // cannot double-refund or both refund and credit the channel.
                var claimFilter = Builders<SuggestedPostSettlementDocument>.Filter.Eq(x => x.Id, candidate.Id) &
                                  Builders<SuggestedPostSettlementDocument>.Filter.In(x => x.Status, expectedStatuses);
                var claimed = await col.FindOneAndUpdateAsync(
                    claimFilter,
                    Builders<SuggestedPostSettlementDocument>.Update.Set(
                        x => x.Status, SuggestedPostSettlementDocument.StatusRefunded),
                    new FindOneAndUpdateOptions<SuggestedPostSettlementDocument>
                    {
                        ReturnDocument = ReturnDocument.Before
                    });

                if (claimed == null)
                {
                    continue;
                }

                await RefundClaimedSettlementAsync(db, messageAppService, queryProcessor, claimed,
                    actorUserId, payerInitiated, objectMessageSender, logger);
                refunded.Add(claimed);
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Failed to refund suggested post settlement {Id}", candidate.Id);
            }
        }

        return refunded;
    }
}
