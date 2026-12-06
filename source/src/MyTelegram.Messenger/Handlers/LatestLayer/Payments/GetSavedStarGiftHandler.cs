using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Specific gifts owned by a profile the caller controls, saved or not.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getSavedStarGift"/> </c></para>
/// </summary>
internal sealed class GetSavedStarGiftHandler(
    IMongoDatabase mongoDatabase,
    IStarGiftAccessService access,
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService)
    : RpcResultObjectHandler<RequestGetSavedStarGift, ISavedStarGifts>
{
    protected override async Task<ISavedStarGifts> HandleCoreAsync(IRequestInput input, RequestGetSavedStarGift obj)
    {
        var docs = new List<SavedStarGiftDocument>();
        foreach (var inputGift in obj.Stargift)
        {
            var resolved = await access.TryResolveSavedAsync(input, inputGift);
            if (resolved != null && docs.All(d => d.Id != resolved.Value.Gift.Id))
            {
                docs.Add(resolved.Value.Gift);
            }
        }

        var builder = await SavedStarGiftTlBuilder.CreateAsync(mongoDatabase, docs);
        var now = DateTime.UtcNow.ToTimestamp();
        var gifts = new TVector<ISavedStarGift>();
        foreach (var doc in docs)
        {
            gifts.Add(await builder.BuildAsync(doc, true, now));
        }

        var users = builder.UserIds.Count > 0
            ? await userConverterService.GetUserListAsync(input, builder.UserIds.ToList(), layer: input.Layer)
            : [];
        var chats = builder.ChannelIds.Count > 0
            ? await chatConverterService.GetChannelListAsync(input, builder.ChannelIds.ToList(), layer: input.Layer)
            : [];

        return new TSavedStarGifts
        {
            Count = gifts.Count,
            Gifts = gifts,
            Chats = new TVector<IChat>(chats.Cast<IChat>()),
            Users = new TVector<IUser>(users.Cast<IUser>()),
        };
    }
}
