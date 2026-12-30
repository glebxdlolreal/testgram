using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// This deployment has no Fragment or TON transaction provider.
/// See https://corefork.telegram.org/method/payments.displayStarGift
/// </summary>
internal sealed class DisplayStarGiftHandler
    : RpcResultObjectHandler<RequestDisplayStarGift, IBool>
{
    protected override Task<IBool> HandleCoreAsync(IRequestInput input, RequestDisplayStarGift obj)
    {
        RpcErrors.RpcErrors400.Unsupported.ThrowRpcError();
        return null!;
    }
}
