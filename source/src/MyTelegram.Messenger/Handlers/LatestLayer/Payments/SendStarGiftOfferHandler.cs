using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Offer to buy someone's collectible gift. The offered amount is reserved until the owner answers
/// or the offer expires; the RPC result carries the created offer message.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.sendStarGiftOffer"/> </c></para>
/// </summary>
internal sealed class SendStarGiftOfferHandler(IStarGiftOfferService offers)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestSendStarGiftOffer, IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestSendStarGiftOffer obj) =>
        await offers.SendAsync(input, obj) ?? null!;
}
