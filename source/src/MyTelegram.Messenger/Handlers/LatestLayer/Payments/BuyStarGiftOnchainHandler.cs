using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// This deployment has no Fragment or TON transaction provider.
/// See https://corefork.telegram.org/method/payments.buyStarGiftOnchain
/// </summary>
internal sealed class BuyStarGiftOnchainHandler
    : RpcResultObjectHandler<RequestBuyStarGiftOnchain, IStarGiftOnchainSalePayload>
{
    protected override Task<IStarGiftOnchainSalePayload> HandleCoreAsync(IRequestInput input, RequestBuyStarGiftOnchain obj)
    {
        RpcErrors.RpcErrors400.Unsupported.ThrowRpcError();
        return null!;
    }
}
