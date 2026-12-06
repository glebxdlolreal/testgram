using EventFlow.Queries;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Queries;
using MyTelegram.Schema;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Processes due published paid suggested-post escrow settlements whose <c>SettleAt</c>
/// (<c>PublishedAt + stars_suggested_post_age_min</c>) has elapsed: verifies the broadcast post
/// still exists (refunding if missing), credits the broadcast channel with net proceeds + nanostars,
/// pushes revenue balance status, and emits <see cref="TMessageActionSuggestedPostSuccess"/> from
/// the broadcast channel into the monoforum topic.
/// See https://corefork.telegram.org/api/suggested-posts
/// </summary>
public sealed class SuggestedPostSettlementProcessor(
    IMongoDatabase mongoDatabase,
    IMessageAppService messageAppService,
    IQueryProcessor queryProcessor,
    IChannelAppService channelAppService,
    IObjectMessageSender? objectMessageSender,
    ILogger<SuggestedPostSettlementProcessor> logger) : ITransientDependency
{
    public async Task<int> ProcessOnceAsync(CancellationToken ct = default)
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var col = mongoDatabase.GetCollection<SuggestedPostSettlementDocument>(
            SuggestedPostRefundHelper.SettlementsCollection);

        var b = Builders<SuggestedPostSettlementDocument>.Filter;
        var filter = b.In(x => x.Status, [
                         SuggestedPostSettlementDocument.StatusPublished,
                         SuggestedPostSettlementDocument.StatusLegacyPending
                     ]) &
                     b.Ne(x => x.SettleAt, null) &
                     b.Lte(x => x.SettleAt, now);

        var due = await col.Find(filter).Limit(100).ToListAsync(ct);
        if (due.Count == 0)
        {
            return 0;
        }

        var settledCount = 0;

        foreach (var candidate in due)
        {
            // Atomically claim the settlement so a concurrent post deletion cannot race with payout.
            var claimFilter = b.Eq(x => x.Id, candidate.Id) &
                              b.In(x => x.Status, [
                                  SuggestedPostSettlementDocument.StatusPublished,
                                  SuggestedPostSettlementDocument.StatusLegacyPending
                              ]);
            var doc = await col.FindOneAndUpdateAsync(
                claimFilter,
                Builders<SuggestedPostSettlementDocument>.Update.Set(
                    x => x.Status, SuggestedPostSettlementDocument.StatusSettling),
                new FindOneAndUpdateOptions<SuggestedPostSettlementDocument>
                {
                    ReturnDocument = ReturnDocument.Before
                },
                cancellationToken: ct);

            if (doc == null)
            {
                continue;
            }

            var previousStatus = doc.Status;
            var isLegacy = previousStatus == SuggestedPostSettlementDocument.StatusLegacyPending;

            try
            {
                // Verify the published broadcast post still exists before releasing escrow funds.
                if (!isLegacy && doc.PublishedChannelMsgId.HasValue)
                {
                    var publishedMsg = await queryProcessor.ProcessAsync(
                        new GetMessageByIdQuery(MessageId.Create(doc.BroadcastChannelId, doc.PublishedChannelMsgId.Value).Value),
                        ct);
                    if (publishedMsg == null)
                    {
                        logger.LogInformation(
                            "Suggested post {Id} published message {MsgId} is missing; refunding payer",
                            doc.Id, doc.PublishedChannelMsgId.Value);
                        await SuggestedPostRefundHelper.RefundClaimedSettlementAsync(
                            mongoDatabase,
                            messageAppService,
                            queryProcessor,
                            doc,
                            actorUserId: doc.PublisherUserId > 0 ? doc.PublisherUserId : doc.ApproverUserId,
                            payerInitiated: false,
                            objectMessageSender: objectMessageSender,
                            logger: logger);
                        continue;
                    }
                }

                // Compute net channel proceeds after commission.
                long netAmount;
                int netNanos;
                if (doc.NetAmount > 0 || doc.NetNanos > 0)
                {
                    netAmount = doc.NetAmount;
                    netNanos = doc.NetNanos;
                }
                else
                {
                    (netAmount, netNanos, _) = SuggestedPostHelper.CalculateNetProceeds(
                        doc.Currency, doc.EffectiveGrossAmount);
                }

                // Credit the broadcast channel revenue ledger now that the age_min hold period has passed.
                // (Legacy "pending" documents were already credited at approval time.)
                if (!isLegacy && (netAmount > 0 || netNanos > 0))
                {
                    await ChannelRevenueHelper.CreditAsync(
                        mongoDatabase,
                        doc.BroadcastChannelId,
                        doc.Currency,
                        netAmount,
                        sourceUserId: doc.AuthorUserId,
                        title: SuggestedPostHelper.TransactionTitle,
                        msgId: doc.PublishedChannelMsgId,
                        transactionId: doc.TransactionId,
                        nanos: netNanos,
                        paidMessages: 1);

                    if (objectMessageSender != null)
                    {
                        var broadcastChannel = await channelAppService.GetAsync((long?)doc.BroadcastChannelId);
                        if (broadcastChannel != null)
                        {
                            await BalancePushHelper.PushChannelRevenueStatusAsync(
                                objectMessageSender,
                                mongoDatabase,
                                doc.BroadcastChannelId,
                                PeerType.Channel,
                                broadcastChannel.CreatorId,
                                doc.Currency);
                        }
                    }
                }

                // Mark settled immediately after crediting so an exception in emitting the service
                // message never double-credits the channel on the next poll tick.
                await col.UpdateOneAsync(
                    b.Eq(x => x.Id, doc.Id),
                    Builders<SuggestedPostSettlementDocument>.Update.Set(
                        x => x.Status, SuggestedPostSettlementDocument.StatusSuccess),
                    cancellationToken: ct);

                IStarsAmount netPrice = ChannelRevenueHelper.BuildAmount(doc.Currency, netAmount, netNanos);
                var action = new TMessageActionSuggestedPostSuccess { Price = netPrice };

                // Spec: reply to the original suggestion if it has not been deleted.
                IInputReplyTo? replyTo = null;
                var originalSuggestion = await queryProcessor.ProcessAsync(
                    new GetMessageByIdQuery(MessageId.Create(doc.MonoforumChannelId, doc.OriginalMsgId).Value),
                    ct);
                if (originalSuggestion != null)
                {
                    replyTo = new TInputReplyToMessage { ReplyToMsgId = doc.OriginalMsgId };
                }

                var senderId = doc.PublisherUserId > 0 ? doc.PublisherUserId : doc.ApproverUserId;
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
                    messageAction: action,
                    // tdesktop renders "{from} has received {count} Stars/Grams" -> must be the broadcast channel.
                    sendAs: doc.BroadcastChannelId.ToChannelPeer(),
                    savedPeerId: new Peer(PeerType.User, doc.AuthorUserId));

                await messageAppService.SendMessageAsync([sendInput]);

                settledCount++;
                logger.LogInformation(
                    "Settled suggested post {Id} for {NetAmount} (+{NetNanos} nanos) {Currency}",
                    doc.Id, netAmount, netNanos, doc.Currency);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to settle suggested post {Id}", doc.Id);
                // Release back to previous status only if still in "settling" (i.e. before channel credit completed).
                await col.UpdateOneAsync(
                    b.Eq(x => x.Id, doc.Id) & b.Eq(x => x.Status, SuggestedPostSettlementDocument.StatusSettling),
                    Builders<SuggestedPostSettlementDocument>.Update.Set(x => x.Status, previousStatus),
                    cancellationToken: ct);
            }
        }

        return settledCount;
    }
}
