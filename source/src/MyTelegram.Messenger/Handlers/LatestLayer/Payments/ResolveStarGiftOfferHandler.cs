using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Accept or decline a purchase offer for one of the caller's collectibles.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.resolveStarGiftOffer"/> </c></para>
/// </summary>
internal sealed class ResolveStarGiftOfferHandler(IStarGiftOfferService offers)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestResolveStarGiftOffer, IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestResolveStarGiftOffer obj) =>
        await offers.ResolveAsync(input, obj.OfferMsgId, obj.Decline) ?? null!;
}
