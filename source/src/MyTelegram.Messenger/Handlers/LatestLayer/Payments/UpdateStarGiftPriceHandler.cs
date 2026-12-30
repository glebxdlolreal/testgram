using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// List an owned collectible for resale in Stars or TON, or delist it with a zero price. Prices must
/// lie within the <c>stars_stargift_resale_amount_*</c> / <c>ton_stargift_resale_amount_*</c> range.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.updateStarGiftPrice"/> </c></para>
/// </summary>
internal sealed class UpdateStarGiftPriceHandler(IMongoDatabase mongoDatabase, IStarGiftAccessService access, IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestUpdateStarGiftPrice, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestUpdateStarGiftPrice obj)
    {
        var (gift, owner) = await access.ResolveSavedAsync(input, obj.Stargift);
        if (!gift.IsUnique || gift.UniqueSlug == null)
        {
            StarGiftErrors.NotUnique();
        }

        var uniqueCol = mongoDatabase.GetCollection<UniqueStarGiftDocument>("unique-star-gifts");
        var unique = await uniqueCol.Find(d => d.Slug == gift.UniqueSlug).FirstOrDefaultAsync();
        if (unique == null || unique.Burned)
        {
            StarGiftErrors.NotFound();
        }

        if (unique!.OwnerUserId != owner.UserId || unique.OwnerChannelId != owner.ChannelId)
        {
            StarGiftErrors.OwnerInvalid();
        }

        var (isTon, amount) = obj.ResellAmount switch
        {
            TStarsTonAmount t => (true, t.Amount),
            TStarsAmount a => (false, a.Amount),
            _ => (false, 0L)
        };

        if (amount < 0 || obj.ResellAmount is TStarsAmount { Nanos: not 0 } || obj.ResellAmount is not (TStarsAmount or TStarsTonAmount))
            StarGiftErrors.Throw(obj.ResellAmount is TStarsAmount { Nanos: not 0 } ? "INPUT_STARS_NANOS_INVALID" : "INPUT_STARS_AMOUNT_INVALID");

        var now = DateTime.UtcNow.ToTimestamp();
        if (amount > 0)
        {
            if (!StarGiftLimits.IsResaleAllowed(isTon, appConfigHelper))
            {
                RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
            }

            var (min, max) = isTon
                ? (StarGiftLimits.GetResaleTonMin(appConfigHelper), StarGiftLimits.GetResaleTonMax(appConfigHelper))
                : (StarGiftLimits.GetResaleStarsMin(appConfigHelper), StarGiftLimits.GetResaleStarsMax(appConfigHelper));
            if (amount < min) StarGiftErrors.Throw("RESELL_STARS_TOO_FEW");
            if (amount > max) StarGiftErrors.Throw("RESELL_STARS_TOO_MUCH");
        }

        var update = Builders<UniqueStarGiftDocument>.Update.Set(d => d.ResaleListedAt, now);
        if (amount <= 0)
        {
            // A zero price delists the gift in both currencies.
            update = update.Set(d => d.ResellStars, 0L).Set(d => d.ResellTon, 0L).Set(d => d.ResaleTonOnly, false);
        }
        else if (isTon)
        {
            // Listing only in TON makes the listing TON-only.
            update = update.Set(d => d.ResellTon, amount).Set(d => d.ResellStars, 0L).Set(d => d.ResaleTonOnly, true);
        }
        else
        {
            update = update.Set(d => d.ResellStars, amount).Set(d => d.ResellTon, 0L).Set(d => d.ResaleTonOnly, false);
        }

        var result = await uniqueCol.UpdateOneAsync(d => d.Id == unique.Id && !d.Burned &&
            d.NftJob == null && d.NftOwnerAddress == null &&
            d.OwnerUserId == owner.UserId && d.OwnerChannelId == owner.ChannelId, update);
        if (result.MatchedCount == 0) StarGiftErrors.OwnerInvalid();
        return new TUpdates { Chats = new TVector<IChat>(), Updates = new TVector<IUpdate>(), Users = new TVector<IUser>(), Date = now, Seq = 0 };
    }
}
