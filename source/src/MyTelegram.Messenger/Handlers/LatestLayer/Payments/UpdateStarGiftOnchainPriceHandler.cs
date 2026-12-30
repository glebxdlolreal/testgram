using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// This deployment has no Fragment or TON transaction provider.
/// See https://corefork.telegram.org/method/payments.updateStarGiftOnchainPrice
/// </summary>
internal sealed class UpdateStarGiftOnchainPriceHandler
    : RpcResultObjectHandler<RequestUpdateStarGiftOnchainPrice, IStarGiftOnchainSalePayload>
{
    protected override Task<IStarGiftOnchainSalePayload> HandleCoreAsync(IRequestInput input, RequestUpdateStarGiftOnchainPrice obj)
    {
        RpcErrors.RpcErrors400.Unsupported.ThrowRpcError();
        return null!;
    }
}
