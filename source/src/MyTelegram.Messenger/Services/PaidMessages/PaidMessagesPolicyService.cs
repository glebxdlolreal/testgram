using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.Privacy;

namespace MyTelegram.Messenger.Services.PaidMessages;

/// <summary>
/// Single source of truth for private-chat paid message pricing and exemptions.
/// See https://corefork.telegram.org/api/paid-messages
/// </summary>
public interface IPaidMessagesPolicyService
{
    /// <summary>
    /// Computes how many Stars <paramref name="senderUserId"/> must pay to send a private message to
    /// <paramref name="recipientUserId"/>:
    /// <list type="bullet">
    ///   <item><c>null</c> — recipient does not require paid messages (or is self/bot/system/deleted).</item>
    ///   <item><c>0</c> — recipient requires paid messages globally, but this sender is exempted.</item>
    ///   <item><c>&gt; 0</c> — sender must pay this amount of Stars per message.</item>
    /// </list>
    /// </summary>
    Task<long?> GetRequiredStarsToSendAsync(long senderUserId, long recipientUserId);

    /// <summary>
    /// Enforces payment when sending a private message from <paramref name="senderUserId"/> to
    /// <paramref name="recipientUserId"/>, debiting Stars, crediting the recipient, recording revenue,
    /// and returning the charged Stars (or <c>null</c> if free).
    /// </summary>
    Task<long?> EnforceAndChargePrivateMessageAsync(long senderUserId, long recipientUserId, long? allowPaidStars, int messageCount = 1);
}

public sealed class PaidMessagesPolicyService(
    IPrivacyAppService privacyAppService,
    IContactAppService contactAppService,
    IUserAppService userAppService,
    IMongoDatabase mongoDatabase,
    IObjectMessageSender objectMessageSender,
    IAppConfigHelper? appConfigHelper = null)
    : IPaidMessagesPolicyService, ITransientDependency
{
    public async Task<long?> GetRequiredStarsToSendAsync(long senderUserId, long recipientUserId)
    {
        if (senderUserId <= 0 || recipientUserId <= 0 || senderUserId == recipientUserId)
        {
            return null;
        }

        if (PeerKindHelper.IsSystemUserId(recipientUserId))
        {
            return null;
        }

        var recipient = await userAppService.GetAsync(recipientUserId);
        if (recipient == null || recipient.Bot || recipient.IsDeleted == true)
        {
            return null;
        }

        var recipientGps = await privacyAppService.GetGlobalPrivacySettingsAsync(recipientUserId);
        var price = recipientGps?.NoncontactPeersPaidStars ?? 0;
        if (price <= 0)
        {
            return null;
        }

        if (PeerKindHelper.IsSystemUserId(senderUserId))
        {
            return 0;
        }

        var sender = await userAppService.GetAsync(senderUserId);
        if (sender == null || sender.Bot || sender.IsDeleted == true)
        {
            return 0;
        }

        // 1. Users in recipient's contact list are exempted.
        var contactType = await contactAppService.GetContactTypeAsync(recipientUserId, senderUserId);
        if (contactType is ContactType.Mutual or ContactType.TargetUserIsMyContact)
        {
            return 0;
        }

        // 2. Explicit exception added via account.toggleNoPaidMessagesException.
        var exceptionsCol = mongoDatabase.GetCollection<BsonDocument>("paid_messages_exceptions");
        var exceptionId = $"exception-{recipientUserId}-{senderUserId}";
        var hasException = await exceptionsCol
            .Find(Builders<BsonDocument>.Filter.Eq("_id", exceptionId))
            .Project(Builders<BsonDocument>.Projection.Include("_id"))
            .Limit(1)
            .AnyAsync();
        if (hasException)
        {
            return 0;
        }

        // 3. Users that recipient has already messaged (outgoing message from recipient to sender).
        var msgCol = mongoDatabase.GetCollection<BsonDocument>("eventflow-messagereadmodel");
        var recipientMessagedSender = await msgCol.Find(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("OwnerPeerId", recipientUserId),
                Builders<BsonDocument>.Filter.Eq("ToPeerId", senderUserId),
                Builders<BsonDocument>.Filter.Eq("ToPeerType", (int)PeerType.User),
                Builders<BsonDocument>.Filter.Eq("Out", true)))
            .Project(Builders<BsonDocument>.Projection.Include("_id"))
            .Limit(1)
            .AnyAsync();
        if (recipientMessagedSender)
        {
            return 0;
        }

        // 4. Users exempted via privacyKeyNoPaidMessages (default is DisallowAll when unconfigured).
        var privacyCol = mongoDatabase.GetCollection<PrivacyDocument>("privacy-readmodel");
        var hasNoPaidPrivacyDoc = await privacyCol
            .Find(p => p.UserId == recipientUserId && p.PrivacyType == PrivacyType.NoPaidMessages)
            .Project(Builders<PrivacyDocument>.Projection.Include(p => p.Id))
            .Limit(1)
            .AnyAsync();
        if (hasNoPaidPrivacyDoc)
        {
            var exemptedByPrivacy = true;
            await privacyAppService.ApplyPrivacyAsync(
                senderUserId,
                recipientUserId,
                _ => exemptedByPrivacy = false,
                [PrivacyType.NoPaidMessages]);
            if (exemptedByPrivacy)
            {
                return 0;
            }
        }

        return price;
    }

    public async Task<long?> EnforceAndChargePrivateMessageAsync(
        long senderUserId,
        long recipientUserId,
        long? allowPaidStars,
        int messageCount = 1)
    {
        var requiredStars = await GetRequiredStarsToSendAsync(senderUserId, recipientUserId) ?? 0;
        if (requiredStars <= 0)
        {
            return null;
        }

        appConfigHelper?.EnsurePaidMessageAllowed(requiredStars);
        var totalStars = GetTotalPrice(requiredStars, messageCount, allowPaidStars);

        var balance = await StarsBalanceHelper.GetBalanceAsync(mongoDatabase, senderUserId);
        if (balance < totalStars)
        {
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
        }

        await StarsBalanceHelper.DebitOrThrowAsync(mongoDatabase, senderUserId, totalStars);
        await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, recipientUserId, totalStars);

        var transactionId = await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, senderUserId, -totalStars,
            peerUserId: recipientUserId, paidMessages: messageCount);
        await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, recipientUserId, totalStars,
            peerUserId: senderUserId, paidMessages: messageCount, transactionId: transactionId);
        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, senderUserId);
        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, recipientUserId);

        var revenueCol = mongoDatabase.GetCollection<BsonDocument>("paid_messages_revenue");
        await revenueCol.InsertOneAsync(new BsonDocument
        {
            ["ReceiverUserId"] = recipientUserId,
            ["SenderUserId"] = senderUserId,
            ["StarsAmount"] = totalStars,
            ["MessageCount"] = messageCount,
            ["MessageId"] = 0,
            ["Date"] = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["Refunded"] = false,
            ["ParentPeerId"] = BsonNull.Value
        });

        return requiredStars;
    }

    internal static long GetTotalPrice(long price, int messageCount, long? allowPaidStars)
    {
        if (messageCount <= 0)
            RpcErrors.RpcErrors400.MessageIdsEmpty.ThrowRpcError();
        if (price > (allowPaidStars ?? 0) / messageCount)
            RpcErrors.RpcErrors403.AllowPaymentRequiredX.ThrowRpcError((int)price);

        return checked(price * messageCount);
    }
}
