using MyTelegram.Messenger.Services.Email;
using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Schema.Auth;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>
/// Request recovery code of a <a href="https://corefork.telegram.org/api/srp">2FA password</a>, only for accounts with a <a href="https://corefork.telegram.org/api/srp#email-verification">recovery email configured</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/auth.requestPasswordRecovery"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class RequestPasswordRecoveryHandler(ITwoFactorService twoFactorService, IEmailSender emailSender)
    : RpcResultObjectHandler<RequestRequestPasswordRecovery, IPasswordRecovery>
{
    protected override async Task<IPasswordRecovery> HandleCoreAsync(IRequestInput input, RequestRequestPasswordRecovery obj)
    {
        var passwordDoc = await twoFactorService.GetPasswordAsync(input.UserId);
        if (passwordDoc == null) RpcErrors.RpcErrors400.PasswordEmpty.ThrowRpcError();
        var pattern = twoFactorService.GetRecoveryEmailPattern(passwordDoc.RecoveryEmail);
        if (string.IsNullOrEmpty(pattern) || pattern == passwordDoc.RecoveryEmail)
        {
            RpcErrors.RpcErrors400.PasswordRecoveryNa.ThrowRpcError();
        }

        // The recovery code is the single factor that resets a 2FA password, so it must come from a CSPRNG.
        // Store it separately from UnconfirmedRecoveryEmail so HasRecovery stays true.
        var recoveryCode = twoFactorService.GenerateNumericCode();
        var delivery = await emailSender.SendVerificationCodeAsync(
            passwordDoc!.RecoveryEmail!,
            "Testgram Password Recovery",
            recoveryCode,
            "Your password recovery code is:");
        if (!delivery.Sent || !await twoFactorService.SetPasswordRecoveryCodeAsync(passwordDoc, recoveryCode))
            RpcErrors.RpcErrors406.SendCodeUnavailable.ThrowRpcError();

        return new TPasswordRecovery
        {
            EmailPattern = pattern
        };
    }
}
