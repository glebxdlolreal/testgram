using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Giveaways;
using MyTelegram.Messenger.Services.Premium;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;
/// <summary>
/// Apply a <a href="https://corefork.telegram.org/api/giveaways">Telegram Premium giftcode »</a>
/// Possible errors
/// Code Type Description
/// 400 GIFT_SLUG_EXPIRED The specified gift slug has expired.
/// 400 GIFT_SLUG_INVALID The specified slug is invalid.
/// 420 PREMIUM_SUB_ACTIVE_UNTIL_%d You already have a premium subscription active until unixtime %d .
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.applyGiftCode"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ApplyGiftCodeHandler(
    IMongoDatabase mongoDatabase,
    IPremiumSubscriptionService premiumSubscriptionService,
    IPremiumPurchaseGate premiumPurchaseGate,
    IObjectMessageSender objectMessageSender,
    IBoostService boostService)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestApplyGiftCode, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestApplyGiftCode obj)
    {
        if (string.IsNullOrWhiteSpace(obj.Slug))
        {
            RpcErrors.RpcErrors400.GiftSlugInvalid.ThrowRpcError();
        }

        var codeCol = mongoDatabase.GetCollection<BsonDocument>(GiveawayDocumentReader.GiftCodesCollectionName);
        var filter = Builders<BsonDocument>.Filter.Eq("Slug", obj.Slug);
        var codeDoc = await codeCol.Find(filter).FirstOrDefaultAsync();

        if (codeDoc == null)
        {
            RpcErrors.RpcErrors400.GiftSlugInvalid.ThrowRpcError();
        }

        if (GiveawayDocumentReader.GetBool(codeDoc!, "Used"))
        {
            RpcErrors.RpcErrors400.GiftSlugExpired.ThrowRpcError();
        }

        // Per Telegram spec (https://corefork.telegram.org/api/giveaways), any user holding an unused
        // gift code slug may redeem it (allowing winners who already have Premium to re-gift the link).
        var days = GiveawayDocumentReader.ResolveGiftCodeDays(codeDoc!);
        var stars = GiveawayDocumentReader.GetNullableInt64(codeDoc!, "Stars");
        var channelId = GiveawayDocumentReader.GetInt64(codeDoc!, "ChannelId");
        var fromUserId = GiveawayDocumentReader.GetNullableInt64(codeDoc!, "FromUserId")
            ?? GiveawayDocumentReader.GetNullableInt64(codeDoc!, "FromId");
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Check active Premium BEFORE atomically claiming the slug so a winner who already has Premium
        // keeps the link valid for re-gifting to someone else.
        if (stars is null or <= 0)
        {
            await premiumPurchaseGate.EnsureAllowedAsync(input.UserId);

            var existingExpiresAt = await premiumSubscriptionService.GetExpiresAtAsync(input.UserId);
            if (existingExpiresAt > now)
            {
                RpcErrors.RpcErrors420.PremiumSubActiveUntilX.ThrowRpcError(
                    (int)Math.Clamp(existingExpiresAt.Value, 0, int.MaxValue));
            }
        }

        // Atomically mark code as used to prevent double redemption races.
        var atomicUpdate = Builders<BsonDocument>.Update
            .Set("Used", true)
            .Set("UsedBy", input.UserId)
            .Set("UsedDate", now);

        var atomicFilter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("Slug", obj.Slug),
            Builders<BsonDocument>.Filter.Or(
                Builders<BsonDocument>.Filter.Exists("Used", false),
                Builders<BsonDocument>.Filter.Eq("Used", false)));

        var result = await codeCol.UpdateOneAsync(atomicFilter, atomicUpdate);
        if (result.MatchedCount == 0)
        {
            RpcErrors.RpcErrors400.GiftSlugExpired.ThrowRpcError();
        }

        if (stars is > 0)
        {
            await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, input.UserId, stars.Value);
            await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, input.UserId, stars.Value, title: "Gift Code",
                gift: true, peerUserId: fromUserId);
            await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, input.UserId);
        }
        else
        {
            // Channel giveaway / direct channel gift codes already granted 4 boosts to the channel,
            // so the redeemer receives Premium without duplicate personal boost slots.
            var isChannelBacked = channelId > 0;
            await premiumSubscriptionService.GrantAsync(
                input.UserId,
                days,
                "gift-code",
                fromUserId,
                gift: !isChannelBacked,
                grantBoostSlots: !isChannelBacked);
        }

        await boostService.MarkGiftCodeBoostClaimedAsync(obj.Slug, input.UserId);

        return new TUpdates
        {
            Updates = new TVector<IUpdate>(),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = now,
            Seq = 0
        };
    }
}
