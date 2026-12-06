using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Reorder the gift collections of an owned profile.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.reorderStarGiftCollections"/> </c></para>
/// </summary>
internal sealed class ReorderStarGiftCollectionsHandler(IStarGiftCollectionService collections)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestReorderStarGiftCollections, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestReorderStarGiftCollections obj)
    {
        await collections.ReorderAsync(input, obj.Peer, obj.Order);
        return new TBoolTrue();
    }
}
