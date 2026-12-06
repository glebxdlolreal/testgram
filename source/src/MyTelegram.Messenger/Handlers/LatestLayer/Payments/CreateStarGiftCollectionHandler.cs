using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Create a gift collection on an owned profile.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.createStarGiftCollection"/> </c></para>
/// </summary>
internal sealed class CreateStarGiftCollectionHandler(IStarGiftCollectionService collections)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestCreateStarGiftCollection, IStarGiftCollection>
{
    protected override Task<IStarGiftCollection> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestCreateStarGiftCollection obj) =>
        collections.CreateAsync(input, obj.Peer, obj.Title, obj.Stargift);
}
