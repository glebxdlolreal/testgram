using MongoDB.Driver;
using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// The gift catalogue. The hash covers everything a client renders (price, supply, resale and the
/// caller's per-user allowance), so a cached list is reused until something visible changes.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getStarGifts"/> </c></para>
/// </summary>
internal sealed class GetStarGiftsHandler(
    IMongoDatabase mongoDatabase,
    IStarGiftPurchaseService purchases,
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService) : RpcResultObjectHandler<RequestGetStarGifts, IStarGifts>
{
    protected override async Task<IStarGifts> HandleCoreAsync(IRequestInput input, RequestGetStarGifts obj)
    {
        // Sort after deserialization so legacy documents missing SortOrder (which deserialize as 0)
        // order consistently with explicit SortOrder = 0 and after negative SortOrder values; in
        // MongoDB BSON order, missing/null sorts before every integer.
        var docs = (await mongoDatabase.GetCollection<StarGiftDocument>("star-gifts")
            .Find(Builders<StarGiftDocument>.Filter.Ne(d => d.Hidden, true))
            .ToListAsync())
            .OrderBy(d => d.SortOrder)
            .ThenBy(d => d.Stars)
            .ThenBy(d => d.GiftId)
            .ToList();
        var extras = await purchases.ExtrasAsync(input.UserId, docs);
        var gifts = docs.Select(d => (IStarGift)StarGiftTlBuilder.FromGift(d, extras[d.GiftId])).ToList();

        var hash = Hash(gifts.Cast<TStarGift>());
        if (obj.Hash != 0 && obj.Hash == hash)
        {
            return new TStarGiftsNotModified();
        }

        var userIds = docs.Where(d => d.ReleasedByPeerType == 0 && d.ReleasedByPeerId > 0).Select(d => d.ReleasedByPeerId!.Value).Distinct().ToList();
        var channelIds = docs.Where(d => d.ReleasedByPeerType == 1 && d.ReleasedByPeerId > 0).Select(d => d.ReleasedByPeerId!.Value).Distinct().ToList();
        var users = userIds.Count > 0 ? await userConverterService.GetUserListAsync(input, userIds) : [];
        var chats = channelIds.Count > 0 ? await chatConverterService.GetChannelListAsync(input, channelIds) : [];

        return new TStarGifts
        {
            Gifts = new TVector<IStarGift>(gifts),
            Hash = hash,
            Chats = new TVector<IChat>(chats.Cast<IChat>()),
            Users = new TVector<IUser>(users.Cast<IUser>())
        };
    }

    /// <summary>Server-defined, stable and never 0 for a non-empty list.</summary>
    private static int Hash(IEnumerable<TStarGift> gifts)
    {
        var numbers = new List<long>();
        foreach (var g in gifts)
        {
            numbers.AddRange([g.Id, g.CalculateFlags(), g.Stars, g.ConvertStars, g.UpgradeStars ?? 0,
                g.AvailabilityRemains ?? -1, g.SoldOut ? 1 : 0, g.AvailabilityResale ?? 0,
                g.ResellMinStars ?? 0, g.PerUserRemains ?? -1, g.LockedUntilDate ?? 0,
                g.UpgradeVariants ?? 0, g.Title == null ? 0 : StarGiftCollectionHelper.StableStringHash(g.Title)]);
        }

        if (numbers.Count == 0) return 0;
        var h = VectorHashHelper.ComputeHash(numbers);
        var folded = (int)(h ^ (h >> 32)) & 0x7FFFFFFF;
        return folded == 0 ? 1 : folded;
    }
}
