using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// This deployment has no Fragment or TON transaction provider.
/// See https://corefork.telegram.org/method/payments.sendStarGiftOnchainOffer
/// </summary>
internal sealed class SendStarGiftOnchainOfferHandler
    : RpcResultObjectHandler<RequestSendStarGiftOnchainOffer, IStarGiftOnchainOfferTx>
{
    protected override Task<IStarGiftOnchainOfferTx> HandleCoreAsync(IRequestInput input, RequestSendStarGiftOnchainOffer obj)
    {
        RpcErrors.RpcErrors400.Unsupported.ThrowRpcError();
        return null!;
    }
}
