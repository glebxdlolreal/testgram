using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// This deployment has no Fragment or TON transaction provider.
/// See https://corefork.telegram.org/method/payments.cancelStarGiftOnchainOffer
/// </summary>
internal sealed class CancelStarGiftOnchainOfferHandler
    : RpcResultObjectHandler<RequestCancelStarGiftOnchainOffer, IStarGiftOnchainOfferTx>
{
    protected override Task<IStarGiftOnchainOfferTx> HandleCoreAsync(IRequestInput input, RequestCancelStarGiftOnchainOffer obj)
    {
        RpcErrors.RpcErrors400.Unsupported.ThrowRpcError();
        return null!;
    }
}
