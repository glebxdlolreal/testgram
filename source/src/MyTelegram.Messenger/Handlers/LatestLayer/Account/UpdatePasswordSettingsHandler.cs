using MyTelegram.Messenger.Services.Email;
using MyTelegram.Messenger.Services.Passport;
using MyTelegram.Messenger.Services.TwoFactor;

using MyTelegram.Messenger.Services.Auth;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Set a new 2FA password
/// <para><c>See <a href="https://corefork.telegram.org/method/account.updatePasswordSettings"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class UpdatePasswordSettingsHandler(
    ISessionFreshnessChecker freshnessChecker, ITwoFactorService twoFactorService,
    IEmailSender emailSender,
    IPassportValueStore passportValueStore,
    IPassportErrorStore passportErrorStore,
    IPassportVerificationStore passportVerificationStore)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestUpdatePasswordSettings, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestUpdatePasswordSettings obj)
    {
        await freshnessChecker.EnsureMatureAsync(input);
        var currentPassword = await twoFactorService.GetPasswordAsync(input.UserId);

        if (currentPassword != null || obj.Password is TInputCheckPasswordSRP)
            await twoFactorService.RequireValidSrpAsync(input.UserId, obj.Password);

        if (obj.NewSettings is not TPasswordInputSettings settings)
        {
            RpcErrors.RpcErrors400.NewSettingsInvalid.ThrowRpcError();
            return null!;
        }

        // Reject inconsistent settings before changing the password or deleting Passport data.
        if ((settings.Flags & 2) != 0 && settings.Email is { Length: > 0 } email && !IsValidEmail(email))
            RpcErrors.RpcErrors400.EmailInvalid.ThrowRpcError();
        if (settings.NewSecureSettings is TSecureSecretSettings { SecureSecret.Length: > 0 } secure &&
            secure.SecureAlgo is not TSecurePasswordKdfAlgoPBKDF2HMACSHA512iter100000)
            RpcErrors.RpcErrors400.NewSaltInvalid.ThrowRpcError();

        // new_algo / new_password_hash / hint all sit behind flag 0. Without this guard a call that only
        // carries new_secure_settings - which is exactly what Telegram Passport setup sends, see
        // https://corefork.telegram.org/passport/encryption#passport-secret-encryption - would fall into
        // the "no new hash, remove the password" branch below and disable 2FA.
        if ((settings.Flags & 1) != 0)
        {
            if (settings.NewAlgo is TPasswordKdfAlgoSHA256SHA256PBKDF2HMACSHA512iter100000SHA256ModPow algo
                && algo.G == SrpConstants.G && algo.P.Span.SequenceEqual(SrpConstants.P2048)
                && algo.Salt1.Length > 0 && algo.Salt2.Length > 0
                && settings.NewPasswordHash is { Length: 256 } && settings.Hint != null)
            {
                // Set new password
                await twoFactorService.SetPasswordAsync(
                    input.UserId,
                    algo.Salt1,
                    algo.Salt2,
                    settings.NewPasswordHash,
                    settings.Hint);
            }
            else if (settings.NewPasswordHash is { Length: 0 })
            {
                if (currentPassword == null)
                {
                    RpcErrors.RpcErrors400.NewSettingsEmpty.ThrowRpcError();
                }

                await twoFactorService.RemovePasswordAsync(input.UserId);

                // "If the password is disabled, all Telegram Passport data is lost" - the passport secret
                // was only ever recoverable through the password, so leaving the documents behind would
                // keep undecryptable copies of the user's ID on the server forever.
                // https://corefork.telegram.org/passport/encryption
                await passportValueStore.DeleteAllAsync(input.UserId);
                await passportErrorStore.ClearAllAsync(input.UserId);
                await passportVerificationStore.ClearAsync(input.UserId);
            }
            else
            {
                RpcErrors.RpcErrors400.NewSettingsInvalid.ThrowRpcError();
            }
        }

        if (settings.NewSecureSettings is TSecureSecretSettings secureSettings)
        {
            if (secureSettings.SecureSecret.Length == 0)
            {
                // An empty secret is how a client drops Telegram Passport without touching the password.
                await twoFactorService.ClearSecureSettingsAsync(input.UserId);
                await passportValueStore.DeleteAllAsync(input.UserId);
                await passportErrorStore.ClearAllAsync(input.UserId);
            }
            else
            {
                var secureAlgo = (TSecurePasswordKdfAlgoPBKDF2HMACSHA512iter100000)secureSettings.SecureAlgo;
                await twoFactorService.SetSecureSettingsAsync(input.UserId,
                    secureAlgo.Salt.ToArray(),
                    secureSettings.SecureSecret.ToArray(),
                    secureSettings.SecureSecretId);
            }
        }

        if ((settings.Flags & 2) != 0 && settings.Email != null)
        {
            if (settings.Email.Length == 0)
            {
                // Passing an empty string with flag bit 1 explicitly clears the recovery email.
                await twoFactorService.ClearRecoveryEmailAsync(input.UserId);
                return new TBoolTrue();
            }

            var codeString = twoFactorService.GenerateNumericCode();
            await twoFactorService.SetRecoveryEmailAsync(input.UserId, settings.Email, codeString);
            await emailSender.SendVerificationCodeAsync(settings.Email, "Testgram Recovery Email Confirmation", codeString);
            RpcErrors.RpcErrors400.EmailUnconfirmedX.ThrowRpcError(codeString.Length);
        }

        return new TBoolTrue();
    }

    private static bool IsValidEmail(string email)
    {
        var at = email.IndexOf('@');
        return at > 0 && at < email.Length - 1 && email.IndexOf('@', at + 1) < 0 && !email.Any(char.IsWhiteSpace);
    }
}
