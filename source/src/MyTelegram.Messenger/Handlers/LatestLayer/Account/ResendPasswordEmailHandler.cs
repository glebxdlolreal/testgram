using MyTelegram.Messenger.Services.Email;
using MyTelegram.Messenger.Services.TwoFactor;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Resend the code to verify an email to use as <a href="https://corefork.telegram.org/api/srp">2FA recovery method</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.resendPasswordEmail"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ResendPasswordEmailHandler(ITwoFactorService twoFactorService, IEmailSender emailSender)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestResendPasswordEmail, MyTelegram.Schema.IBool>
{
    protected override async Task<MyTelegram.Schema.IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestResendPasswordEmail obj)
    {
        var unconfirmedEmail = await twoFactorService.GetUnconfirmedRecoveryEmailAsync(input.UserId);
        if (string.IsNullOrEmpty(unconfirmedEmail))
        {
            RpcErrors.RpcErrors400.EmailHashExpired.ThrowRpcError();
        }

        var codeString = twoFactorService.GenerateNumericCode();
        await twoFactorService.SetRecoveryEmailAsync(input.UserId, unconfirmedEmail!, codeString);
        await emailSender.SendVerificationCodeAsync(unconfirmedEmail!, "Testgram Recovery Email Confirmation", codeString);
        return new MyTelegram.Schema.TBoolTrue();
    }
}
