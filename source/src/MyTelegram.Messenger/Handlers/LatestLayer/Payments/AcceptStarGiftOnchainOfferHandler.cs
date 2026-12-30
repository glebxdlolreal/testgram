using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// This deployment has no Fragment or TON transaction provider.
/// See https://corefork.telegram.org/method/payments.acceptStarGiftOnchainOffer
/// </summary>
internal sealed class AcceptStarGiftOnchainOfferHandler
    : RpcResultObjectHandler<RequestAcceptStarGiftOnchainOffer, IStarGiftOnchainOfferTx>
{
    protected override Task<IStarGiftOnchainOfferTx> HandleCoreAsync(IRequestInput input, RequestAcceptStarGiftOnchainOffer obj)
    {
        RpcErrors.RpcErrors400.Unsupported.ThrowRpcError();
        return null!;
    }
}
