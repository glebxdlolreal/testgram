using MyTelegram.Messenger.Services.Email;
using MyTelegram.Messenger.Services.Passport;
using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Schema;
using MyTelegram.Schema.Account;
using MyTelegram.Schema.Auth;
using IAuthorization = MyTelegram.Schema.Auth.IAuthorization;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>
/// Reset the <a href="https://corefork.telegram.org/api/srp">2FA password</a> using the recovery code sent using <a href="https://corefork.telegram.org/method/auth.requestPasswordRecovery">auth.requestPasswordRecovery</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/auth.recoverPassword"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class RecoverPasswordHandler(
    ITwoFactorService twoFactorService,
    IEmailSender emailSender,
    IUserAppService userAppService,
    ILayeredService<IAuthorizationConverter> layeredService,
    IUserConverterService userConverterService,
    IPhotoAppService photoAppService,
    IEventBus eventBus,
    MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard authKeyBindingGuard,
    IPassportValueStore? passportValueStore = null,
    IPassportErrorStore? passportErrorStore = null,
    IPassportVerificationStore? passportVerificationStore = null)
    : RpcResultObjectHandler<RequestRecoverPassword, IAuthorization>
{
    protected override async Task<IAuthorization> HandleCoreAsync(IRequestInput input, RequestRecoverPassword obj)
    {
        if (string.IsNullOrEmpty(obj.Code))
            RpcErrors.RpcErrors400.CodeEmpty.ThrowRpcError();

        var passwordDoc = await twoFactorService.GetPasswordAsync(input.UserId);
        if (passwordDoc == null)
            RpcErrors.RpcErrors400.PasswordEmpty.ThrowRpcError();

        await authKeyBindingGuard.EnsureAlternativeLoginAsync(input.PermAuthKeyId, input.UserId);
        var checkResult = await twoFactorService.ConsumeRecoveryCodeAsync(input.UserId, obj.Code);
        if (checkResult == RecoveryCodeCheckResult.ExpiredOrMissing)
            RpcErrors.RpcErrors400.PasswordRecoveryExpired.ThrowRpcError();
        if (checkResult == RecoveryCodeCheckResult.CodeInvalid)
            RpcErrors.RpcErrors400.CodeInvalid.ThrowRpcError();

        await authKeyBindingGuard.ClaimVerifiedOwnershipAsync(input.PermAuthKeyId, input.UserId);

        var newSettings = obj.NewSettings as TPasswordInputSettings;
        if (newSettings != null)
        {
            if (newSettings.NewAlgo is TPasswordKdfAlgoSHA256SHA256PBKDF2HMACSHA512iter100000SHA256ModPow algo
                && newSettings.NewPasswordHash is { Length: > 0 })
            {
                await twoFactorService.SetPasswordAsync(
                    input.UserId,
                    algo.Salt1,
                    algo.Salt2,
                    newSettings.NewPasswordHash,
                    newSettings.Hint);
                await twoFactorService.ClearPasswordResetStateAsync(input.UserId);

                if (!string.IsNullOrEmpty(newSettings.Email))
                {
                    var codeString = twoFactorService.GenerateNumericCode();
                    await twoFactorService.SetRecoveryEmailAsync(input.UserId, newSettings.Email, codeString);
                    await emailSender.SendVerificationCodeAsync(
                        newSettings.Email,
                        "Testgram Recovery Email Confirmation",
                        codeString);
                }
            }
            else if (newSettings.NewAlgo is TPasswordKdfAlgoUnknown || newSettings.NewPasswordHash == null || newSettings.NewPasswordHash.Length == 0)
            {
                await RemovePasswordAndPassportAsync(input.UserId);
            }
        }
        else
        {
            await RemovePasswordAndPassportAsync(input.UserId);
        }

        var userReadModel = await userAppService.GetAsync(input.UserId);
        if (userReadModel == null)
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();

        await eventBus.PublishAsync(new BindUserIdToSessionEvent(userReadModel!.UserId, input.AuthKeyId, input.PermAuthKeyId, input.AccessHashKeyId));
        await eventBus.PublishAsync(new UserSignInSuccessEvent(input.ReqMsgId, input.AuthKeyId, input.PermAuthKeyId, userReadModel.UserId, PasswordState.None));

        var photos = await photoAppService.GetPhotosAsync(userReadModel);
        var user = userConverterService.ToUser(input, userReadModel, photos);
        user.Self = true;
        return layeredService.GetConverter(input.Layer).CreateAuthorization(user);
    }

    private async Task RemovePasswordAndPassportAsync(long userId)
    {
        await twoFactorService.RemovePasswordAsync(userId);
        await twoFactorService.ClearPasswordResetStateAsync(userId);
        if (passportValueStore != null) await passportValueStore.DeleteAllAsync(userId);
        if (passportErrorStore != null) await passportErrorStore.ClearAllAsync(userId);
        if (passportVerificationStore != null) await passportVerificationStore.ClearAsync(userId);
    }
}
