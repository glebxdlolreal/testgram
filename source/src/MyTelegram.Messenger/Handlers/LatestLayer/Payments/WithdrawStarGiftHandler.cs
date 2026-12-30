using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.TwoFactor;

using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// This deployment has no Fragment or TON transaction provider.
/// See https://corefork.telegram.org/method/payments.withdrawStarGift
/// </summary>
internal sealed class WithdrawStarGiftHandler(IStarGiftAccessService access, ITwoFactorService twoFactorService)
    : RpcResultObjectHandler<RequestWithdrawStarGift, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestWithdrawStarGift obj)
    {
        await GetStarGiftWithdrawalUrlHandler.ValidateAsync(access, twoFactorService, input, obj.Stargift, obj.TmpPassword);
        RpcErrors.RpcErrors400.Unsupported.ThrowRpcError();
        return null!;
    }
}
