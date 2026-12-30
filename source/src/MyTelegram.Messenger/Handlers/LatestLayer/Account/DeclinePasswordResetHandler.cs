using MyTelegram.Messenger.Services.TwoFactor;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>Cancel a pending reset. See https://corefork.telegram.org/method/account.declinePasswordReset</summary>
internal sealed class DeclinePasswordResetHandler(ITwoFactorService twoFactorService)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestDeclinePasswordReset, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Account.RequestDeclinePasswordReset obj)
    {
        if (!await twoFactorService.DeclinePasswordResetAsync(input.UserId))
        {
            RpcErrors.RpcErrors400.ResetRequestMissing.ThrowRpcError();
        }

        return new TBoolTrue();
    }
}
