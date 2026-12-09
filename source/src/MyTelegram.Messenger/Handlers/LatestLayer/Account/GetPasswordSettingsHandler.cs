using MyTelegram.Messenger.Services.TwoFactor;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Get private info associated to the password info (recovery email, telegram <a href="https://corefork.telegram.org/passport">passport</a> info &amp; so on)
/// Possible errors
/// Code Type Description
/// 400 PASSWORD_HASH_INVALID The provided password hash is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.getPasswordSettings"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetPasswordSettingsHandler(ITwoFactorService twoFactorService)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestGetPasswordSettings, MyTelegram.Schema.Account.IPasswordSettings>
{
    protected override async Task<MyTelegram.Schema.Account.IPasswordSettings> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestGetPasswordSettings obj)
    {
        var passwordDoc = await twoFactorService.GetPasswordAsync(input.UserId);
        if (passwordDoc != null)
        {
            // When 2FA is enabled, a valid SRP proof is mandatory; TInputCheckPasswordEmpty must NEVER bypass verification.
            if (obj.Password is not TInputCheckPasswordSRP srp)
            {
                RpcErrors.RpcErrors400.PasswordHashInvalid.ThrowRpcError();
                return null!;
            }

            var ok = await twoFactorService.VerifySrpAsync(input.UserId, srp.SrpId, srp.A.ToArray(), srp.M1.ToArray());
            if (!ok)
            {
                RpcErrors.RpcErrors400.PasswordHashInvalid.ThrowRpcError();
                return null!;
            }
        }
        else if (obj.Password is TInputCheckPasswordSRP)
        {
            RpcErrors.RpcErrors400.PasswordHashInvalid.ThrowRpcError();
            return null!;
        }

        var recoveryEmail = await twoFactorService.GetRecoveryEmailAsync(input.UserId);
        var secureSettings = await twoFactorService.GetSecureSettingsAsync(input.UserId);

        return new MyTelegram.Schema.Account.TPasswordSettings
        {
            Email = recoveryEmail,
            // The encrypted passport secret. Without it the client cannot decrypt a single stored
            // document. https://corefork.telegram.org/passport/encryption#passport-secret-decryption
            SecureSettings = secureSettings == null
                ? null
                : new TSecureSecretSettings
                {
                    SecureAlgo = new TSecurePasswordKdfAlgoPBKDF2HMACSHA512iter100000
                    {
                        Salt = secureSettings.Salt
                    },
                    SecureSecret = secureSettings.SecureSecret,
                    SecureSecretId = secureSettings.SecureSecretId
                }
        };
    }
}
