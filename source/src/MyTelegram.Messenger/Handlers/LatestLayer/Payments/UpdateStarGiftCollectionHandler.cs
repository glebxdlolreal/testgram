using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Rename a gift collection, add, remove or reorder its gifts.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.updateStarGiftCollection"/> </c></para>
/// </summary>
internal sealed class UpdateStarGiftCollectionHandler(IStarGiftCollectionService collections)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestUpdateStarGiftCollection, IStarGiftCollection>
{
    protected override Task<IStarGiftCollection> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestUpdateStarGiftCollection obj) =>
        collections.UpdateAsync(input, obj.Peer, obj.CollectionId, obj.Title, obj.DeleteStargift, obj.AddStargift, obj.Order);
}
