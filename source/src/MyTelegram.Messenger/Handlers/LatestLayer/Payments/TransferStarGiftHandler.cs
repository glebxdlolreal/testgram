using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Transfer an owned collectible gift for free (<c>transfer_stars</c> is 0).
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.transferStarGift"/> </c></para>
/// </summary>
internal sealed class TransferStarGiftHandler(IStarGiftCollectibleService collectibles)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestTransferStarGift, IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestTransferStarGift obj) =>
        await collectibles.TransferAsync(input, obj.Stargift, obj.ToId, viaPaymentForm: false) ?? null!;
}
