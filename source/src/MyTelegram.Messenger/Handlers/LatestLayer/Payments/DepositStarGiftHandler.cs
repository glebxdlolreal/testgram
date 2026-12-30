using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// This deployment has no Fragment or TON transaction provider.
/// See https://corefork.telegram.org/method/payments.depositStarGift
/// </summary>
internal sealed class DepositStarGiftHandler
    : RpcResultObjectHandler<RequestDepositStarGift, IStarGiftDepositPayload>
{
    protected override Task<IStarGiftDepositPayload> HandleCoreAsync(IRequestInput input, RequestDepositStarGift obj)
    {
        RpcErrors.RpcErrors400.Unsupported.ThrowRpcError();
        return null!;
    }
}
