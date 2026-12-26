using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Schema;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

internal static class MonoforumCompatibilityHelper
{
    public const int StarsSuggestedPostAmountMin = 5;
    public const int StarsSuggestedPostAmountMax = 100000;
    public const long TonSuggestedPostAmountMin = 10000000L;
    public const long TonSuggestedPostAmountMax = 10000000000000L;

    public static Task<(IChannelReadModel? Channel, long? PaidMessageStars)> TryChargeMonoforumMessageAsync(
        IRequestInput input,
        Peer toPeer,
        Peer? savedPeerId,
        long? allowPaidStars,
        IQueryProcessor queryProcessor,
        IMongoDatabase mongoDatabase,
        IObjectMessageSender? objectMessageSender = null,
        IAppConfigHelper? appConfigHelper = null,
        int messageCount = 1) =>
        TryChargeMonoforumMessageAsync(input.UserId, toPeer, savedPeerId, allowPaidStars, queryProcessor,
            mongoDatabase, objectMessageSender, appConfigHelper, messageCount);

    public static async Task<(IChannelReadModel? Channel, long? PaidMessageStars)> TryChargeMonoforumMessageAsync(
        long userId,
        Peer toPeer,
        Peer? savedPeerId,
        long? allowPaidStars,
        IQueryProcessor queryProcessor,
        IMongoDatabase mongoDatabase,
        IObjectMessageSender? objectMessageSender = null,
        IAppConfigHelper? appConfigHelper = null,
        int messageCount = 1)
    {
        if (toPeer.PeerType != PeerType.Channel)
            return (null, null);

        var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(toPeer.PeerId));
        if (channel == null)
            return (channel, null);

        // Item 16: when sending a paid message to a regular group/broadcast channel
        // (non-monoforum), credit the recipient channel's revenue ledger so admins can
        // see the income via payments.getStarsRevenueStats and withdraw it.
        if (!channel.IsMonoforum)
        {
            var groupRequiredStars = channel.SendPaidMessagesStars ?? 0;
            if (groupRequiredStars <= 0)
                return (channel, null);

            // Admins/creator are exempt — they don't pay to post in their own channel.
            if (channel.CreatorId == userId)
                return (channel, null);
            var adminCol = mongoDatabase.GetCollection<BsonDocument>("eventflow-chatadminreadmodel");
            var adminDoc = await adminCol.Find(
                Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Eq("PeerId", toPeer.PeerId),
                    Builders<BsonDocument>.Filter.Eq("AdminId", userId)
                )).FirstOrDefaultAsync();
            if (adminDoc != null)
                return (channel, null);

            appConfigHelper?.EnsurePaidMessageAllowed(groupRequiredStars);
            if ((allowPaidStars ?? 0) < groupRequiredStars)
                RpcErrors.RpcErrors403.AllowPaymentRequiredX.ThrowRpcError((int)groupRequiredStars);

            var groupBalance = await StarsBalanceHelper.GetBalanceAsync(mongoDatabase, userId);
            if (groupBalance < groupRequiredStars)
                RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();

            await StarsBalanceHelper.DebitOrThrowAsync(mongoDatabase, userId, groupRequiredStars);
            var groupTransactionId = await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, userId, -groupRequiredStars,
                peerChannelId: toPeer.PeerId, title: "Paid message",
                paidMessages: messageCount);
            await ChannelRevenueHelper.CreditAsync(mongoDatabase, toPeer.PeerId,
                ChannelRevenueHelper.StarsCurrency, groupRequiredStars,
                sourceUserId: userId, transactionId: groupTransactionId,
                title: "Paid message revenue", paidMessages: messageCount);

            if (objectMessageSender != null)
            {
                await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, userId);
                await BalancePushHelper.PushChannelRevenueStatusAsync(objectMessageSender, mongoDatabase,
                    channel, ChannelRevenueHelper.StarsCurrency);
            }

            return (channel, groupRequiredStars);
        }

        var topicPeer = savedPeerId ?? new Peer(PeerType.User, userId);
        if (topicPeer.PeerType != PeerType.User)
            RpcErrors.RpcErrors400.ReplyToMonoforumPeerInvalid.ThrowRpcError();

        if (topicPeer.PeerId != userId)
            return (channel, null);

        // The paid-message price is configured via channels.updatePaidMessagesPrice on the
        // BROADCAST side of the monoforum pair, not on the private monoforum channel that
        // toPeer points to. We must follow LinkedMonoforumId back to the broadcast channel
        // to read SendPaidMessagesStars; falling back to the monoforum-local value keeps
        // this forward-compatible with deployments that may write it on both sides.
        var broadcastChannel = channel.LinkedMonoforumId.HasValue
            ? await queryProcessor.ProcessAsync(new GetChannelByIdQuery(channel.LinkedMonoforumId.Value))
            : null;
        var requiredStars = (broadcastChannel?.SendPaidMessagesStars
                             ?? channel.SendPaidMessagesStars) ?? 0;
        if (requiredStars <= 0)
            return (channel, null);

        var exceptionsCol = mongoDatabase.GetCollection<BsonDocument>("paid_messages_exceptions");
        var exception = await exceptionsCol.Find(Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("ParentPeerId", toPeer.PeerId),
            Builders<BsonDocument>.Filter.Eq("TargetUserId", userId)
        )).FirstOrDefaultAsync();

        if (exception != null)
            return (channel, null);

        appConfigHelper?.EnsurePaidMessageAllowed(requiredStars);
        if ((allowPaidStars ?? 0) < requiredStars)
            RpcErrors.RpcErrors403.AllowPaymentRequiredX.ThrowRpcError((int)requiredStars);

        var balance = await StarsBalanceHelper.GetBalanceAsync(mongoDatabase, userId);
        if (balance < requiredStars)
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();

        // Debit sender stars; credit revenue to the BROADCAST channel (the public side
        // of the monoforum), not to the creator's personal wallet.
        var revenueChannelId = channel.LinkedMonoforumId ?? toPeer.PeerId;
        await StarsBalanceHelper.DebitOrThrowAsync(mongoDatabase, userId, requiredStars);
        var transactionId = await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, userId, -requiredStars,
            peerChannelId: revenueChannelId,
            title: "Paid message",
            paidMessages: messageCount);
        await ChannelRevenueHelper.CreditAsync(mongoDatabase, revenueChannelId,
            ChannelRevenueHelper.StarsCurrency, requiredStars,
            sourceUserId: userId, transactionId: transactionId,
            title: "Paid message revenue", paidMessages: messageCount);

        var revenueCol = mongoDatabase.GetCollection<BsonDocument>("paid_messages_revenue");
        await revenueCol.InsertOneAsync(new BsonDocument
        {
            ["ReceiverUserId"] = channel.CreatorId,
            ["SenderUserId"] = userId,
            ["StarsAmount"] = requiredStars,
            ["MessageId"] = 0,
            ["Date"] = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["Refunded"] = false,
            ["ParentPeerId"] = toPeer.PeerId
        });

        if (objectMessageSender != null)
        {
            await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, userId);
            await BalancePushHelper.PushChannelRevenueStatusAsync(objectMessageSender, mongoDatabase,
                broadcastChannel ?? channel, ChannelRevenueHelper.StarsCurrency);
        }

        return (channel, requiredStars);
    }

    public static void ValidateSuggestedPostOrThrow(ISuggestedPost? suggestedPost, bool isMonoforum)
    {
        if (suggestedPost == null)
            return;

        if (!isMonoforum)
            RpcErrors.RpcErrors400.SuggestedPostPeerInvalid.ThrowRpcError();

        SuggestedPostHelper.ValidatePriceOrThrow(suggestedPost.Price);
    }

    public static TMessageActionSuggestedPostApproval CreateApprovalAction(
        ISuggestedPost? suggestedPost,
        bool rejected,
        bool balanceTooLow,
        string? rejectComment,
        int? scheduleDateOverride)
    {
        return SuggestedPostHelper.BuildApprovalAction(
            suggestedPost,
            rejected,
            balanceTooLow,
            rejectComment,
            scheduleDateOverride ?? (suggestedPost as TSuggestedPost)?.ScheduleDate);
    }
}
