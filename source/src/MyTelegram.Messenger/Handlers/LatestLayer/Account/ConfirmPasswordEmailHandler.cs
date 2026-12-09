using MyTelegram.Messenger.Services.TwoFactor;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Verify an email to use as <a href="https://corefork.telegram.org/api/srp">2FA recovery method</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.confirmPasswordEmail"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ConfirmPasswordEmailHandler(ITwoFactorService twoFactorService)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestConfirmPasswordEmail, MyTelegram.Schema.IBool>
{
    protected override async Task<MyTelegram.Schema.IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestConfirmPasswordEmail obj)
    {
        var result = await twoFactorService.ConfirmUnconfirmedEmailAsync(input.UserId, obj.Code);
        switch (result)
        {
            case RecoveryCodeCheckResult.ExpiredOrMissing:
                RpcErrors.RpcErrors400.EmailHashExpired.ThrowRpcError();
                break;
            case RecoveryCodeCheckResult.CodeInvalid:
                RpcErrors.RpcErrors400.CodeInvalid.ThrowRpcError();
                break;
        }

        return new MyTelegram.Schema.TBoolTrue();
    }
}
