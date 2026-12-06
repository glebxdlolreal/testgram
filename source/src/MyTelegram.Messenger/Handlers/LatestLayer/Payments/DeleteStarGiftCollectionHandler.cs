using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Delete a gift collection.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.deleteStarGiftCollection"/> </c></para>
/// </summary>
internal sealed class DeleteStarGiftCollectionHandler(IStarGiftCollectionService collections)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestDeleteStarGiftCollection, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestDeleteStarGiftCollection obj)
    {
        await collections.DeleteAsync(input, obj.Peer, obj.CollectionId);
        return new TBoolTrue();
    }
}
