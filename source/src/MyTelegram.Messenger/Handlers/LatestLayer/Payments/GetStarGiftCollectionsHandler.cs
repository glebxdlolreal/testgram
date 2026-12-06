using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// List the gift collections of a profile. The hash is the one clients compute from the
/// <c>starGiftCollection.hash</c> fields of the cached list.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getStarGiftCollections"/> </c></para>
/// </summary>
internal sealed class GetStarGiftCollectionsHandler(IStarGiftAccessService access, IStarGiftCollectionService collections)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetStarGiftCollections, IStarGiftCollections>
{
    protected override async Task<IStarGiftCollections> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetStarGiftCollections obj)
    {
        var owner = await access.ResolveOwnerAsync(input, obj.Peer);
        var list = await collections.ListAsync(owner);
        if (obj.Hash != 0 && list.Count > 0 && StarGiftCollectionHelper.ListHash(list) == obj.Hash)
        {
            return new TStarGiftCollectionsNotModified();
        }

        return new TStarGiftCollections { Collections = new TVector<IStarGiftCollection>(list) };
    }
}
