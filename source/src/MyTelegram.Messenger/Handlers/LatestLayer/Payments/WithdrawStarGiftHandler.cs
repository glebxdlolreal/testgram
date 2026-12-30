using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Messenger.Services.Auth;

using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// See https://corefork.telegram.org/method/payments.withdrawStarGift
/// </summary>
internal sealed class WithdrawStarGiftHandler(IStarGiftAccessService access, ITwoFactorService twoFactorService,
    ISessionFreshnessChecker freshness, IGiftChainService chain)
    : RpcResultObjectHandler<RequestWithdrawStarGift, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestWithdrawStarGift obj)
    {
        var gift = await GetStarGiftWithdrawalUrlHandler.ValidateAsync(access, twoFactorService, input, obj.Stargift, obj.TmpPassword, freshness);
        await chain.Withdraw(input, gift, obj.KeepOnProfile, false);
        return new TBoolTrue();
    }
}
