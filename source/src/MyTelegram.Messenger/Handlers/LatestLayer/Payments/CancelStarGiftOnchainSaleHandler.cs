using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// This deployment has no Fragment or TON transaction provider.
/// See https://corefork.telegram.org/method/payments.cancelStarGiftOnchainSale
/// </summary>
internal sealed class CancelStarGiftOnchainSaleHandler
    : RpcResultObjectHandler<RequestCancelStarGiftOnchainSale, IStarGiftOnchainSalePayload>
{
    protected override Task<IStarGiftOnchainSalePayload> HandleCoreAsync(IRequestInput input, RequestCancelStarGiftOnchainSale obj)
    {
        RpcErrors.RpcErrors400.Unsupported.ThrowRpcError();
        return null!;
    }
}
