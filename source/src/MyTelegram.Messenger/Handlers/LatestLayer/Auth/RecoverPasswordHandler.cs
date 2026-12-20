using MyTelegram.Messenger.Services.Email;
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
    MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard authKeyBindingGuard)
    : RpcResultObjectHandler<RequestRecoverPassword, IAuthorization>
{
    protected override async Task<IAuthorization> HandleCoreAsync(IRequestInput input, RequestRecoverPassword obj)
    {
        if (string.IsNullOrWhiteSpace(obj.Code))
            RpcErrors.RpcErrors400.CodeEmpty.ThrowRpcError();

        var passwordDoc = await twoFactorService.GetPasswordAsync(input.UserId);
        if (passwordDoc == null)
            RpcErrors.RpcErrors400.PasswordEmpty.ThrowRpcError();

        await authKeyBindingGuard.EnsureAlternativeLoginAsync(input.PermAuthKeyId, input.UserId);
        RecoveryPassword? replacement = null;
        if (obj.NewSettings != null)
        {
            if (obj.NewSettings is not TPasswordInputSettings settings ||
                settings.NewAlgo is not TPasswordKdfAlgoSHA256SHA256PBKDF2HMACSHA512iter100000SHA256ModPow algo ||
                algo.G != SrpConstants.G || !algo.P.Span.SequenceEqual(SrpConstants.P2048) ||
                algo.Salt1.Length == 0 || algo.Salt2.Length == 0 || settings.NewPasswordHash is not { Length: 256 } ||
                settings.Hint == null || settings.NewSecureSettings != null)
            {
                RpcErrors.RpcErrors400.NewSettingsInvalid.ThrowRpcError();
                return null!;
            }
            string? confirmation = null;
            if (!string.IsNullOrEmpty(settings.Email))
            {
                if (!System.Net.Mail.MailAddress.TryCreate(settings.Email, out var address) || address.Address != settings.Email)
                    RpcErrors.RpcErrors400.EmailInvalid.ThrowRpcError();
                RequireValidCode(await twoFactorService.CheckRecoveryCodeAsync(input.UserId, obj.Code));
                confirmation = twoFactorService.GenerateNumericCode();
                var delivery = await emailSender.SendVerificationCodeAsync(settings.Email,
                    "Testgram Recovery Email Confirmation", confirmation);
                if (!delivery.Sent) RpcErrors.RpcErrors406.SendCodeUnavailable.ThrowRpcError();
            }
            replacement = new(algo.Salt1, algo.Salt2, settings.NewPasswordHash, settings.Hint, settings.Email, confirmation);
        }
        RequireValidCode(await twoFactorService.RecoverAsync(input.UserId, obj.Code, replacement));
        await authKeyBindingGuard.ClaimVerifiedOwnershipAsync(input.PermAuthKeyId, input.UserId);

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

    private static void RequireValidCode(RecoveryCodeCheckResult result)
    {
        if (result == RecoveryCodeCheckResult.CodeInvalid) RpcErrors.RpcErrors400.CodeInvalid.ThrowRpcError();
        if (result != RecoveryCodeCheckResult.Ok) RpcErrors.RpcErrors400.PasswordRecoveryExpired.ThrowRpcError();
    }
}
