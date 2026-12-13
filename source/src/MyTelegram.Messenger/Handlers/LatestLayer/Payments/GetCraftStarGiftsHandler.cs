using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;
/// <summary>
/// Possible errors
/// Code Type Description
/// 400 STARGIFT_INVALID The passed gift is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getCraftStarGifts"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetCraftStarGiftsHandler(IMongoDatabase mongoDatabase, IUserConverterService userConverterService,
    IChatConverterService chatConverterService) : RpcResultObjectHandler<RequestGetCraftStarGifts, ISavedStarGifts>
{
    protected override async Task<ISavedStarGifts> HandleCoreAsync(IRequestInput input, RequestGetCraftStarGifts obj)
    {
        if (obj.GiftId == 0 || !await mongoDatabase.GetCollection<StarGiftDocument>("star-gifts").Find(d => d.GiftId == obj.GiftId).AnyAsync())
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();

        var docs = await mongoDatabase.GetCollection<SavedStarGiftDocument>("saved-star-gifts")
            .Find(d => d.OwnerUserId == input.UserId && d.OwnerChannelId == 0 && d.GiftId == obj.GiftId && d.IsUnique && !d.Converted)
            .SortByDescending(d => d.Date).ThenBy(d => d.Id).ToListAsync();
        var builder = await SavedStarGiftTlBuilder.CreateAsync(mongoDatabase, docs);
        var eligible = docs.Where(d => builder.GetUnique(d) is { } u && u.OwnerUserId == input.UserId &&
            u.GiftId == obj.GiftId && UniqueStarGiftHelper.CanCraftAt(u).HasValue).DistinctBy(d => d.UniqueSlug).ToList();
        var skip = int.TryParse(obj.Offset, out var offset) && offset > 0 ? offset : 0;
        var limit = obj.Limit > 0 ? Math.Min(obj.Limit, 100) : 100;
        var gifts = new TVector<ISavedStarGift>();
        foreach (var doc in eligible.Skip(skip).Take(limit)) gifts.Add(await builder.BuildAsync(doc, true));

        var users = builder.UserIds.Count > 0
            ? await userConverterService.GetUserListAsync(input, builder.UserIds.ToList())
            : [];
        var chats = builder.ChannelIds.Count > 0
            ? await chatConverterService.GetChannelListAsync(input, builder.ChannelIds.ToList())
            : [];

        return new TSavedStarGifts
        {
            Count = eligible.Count,
            NextOffset = skip + gifts.Count < eligible.Count ? (skip + gifts.Count).ToString() : null,
            Gifts = gifts,
            Chats = new TVector<IChat>(chats.Cast<IChat>()),
            Users = new TVector<IUser>(users.Cast<IUser>()),
        };
    }
}
