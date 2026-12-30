using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// This deployment has no Fragment or TON transaction provider.
/// See https://corefork.telegram.org/method/payments.declineStarGiftOnchainOffer
/// </summary>
internal sealed class DeclineStarGiftOnchainOfferHandler
    : RpcResultObjectHandler<RequestDeclineStarGiftOnchainOffer, IUpdates>
{
    protected override Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestDeclineStarGiftOnchainOffer obj)
    {
        RpcErrors.RpcErrors400.Unsupported.ThrowRpcError();
        return null!;
    }
}
