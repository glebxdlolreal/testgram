using System.Security.Cryptography;
using MyTelegram.Messenger.Services.ApiApps;
using MyTelegram.Messenger.Services.Auth;
using MyTelegram.Messenger.Services.TwoFactor;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>
/// Generate a login token, for <a href="https://corefork.telegram.org/api/qr-login">login via QR code</a>.<br/>
/// The generated login token should be encoded using base64url, then shown as a <code>tg://login?token=base64encodedtoken</code> <a href="https://corefork.telegram.org/api/links#qr-code-login-links">deep link »</a> in the QR code.For more info, see <a href="https://corefork.telegram.org/api/qr-login">login via QR code</a>.
/// Possible errors
/// Code Type Description
/// 400 API_ID_INVALID API ID invalid.
/// 400 API_ID_PUBLISHED_FLOOD This API id was published somewhere, you can't use it now.
/// <para><c>See <a href="https://corefork.telegram.org/method/auth.exportLoginToken"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class ExportLoginTokenHandler(
    ILoginTokenStore loginTokenStore,
    ITwoFactorService twoFactorService,
    ICommandBus commandBus,
    IRandomHelper randomHelper,
    IEventBus eventBus,
    IUserAppService userAppService,
    ILayeredService<IAuthorizationConverter> layeredService,
    IUserConverterService userConverterService,
    IPhotoAppService photoAppService,
    IApiAppService apiAppService,
    MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard authKeyBindingGuard,
    IOptionsMonitor<MyTelegramMessengerServerOptions>? options = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Auth.RequestExportLoginToken, MyTelegram.Schema.Auth.ILoginToken>
{
    protected override async Task<ILoginToken> HandleCoreAsync(IRequestInput input, RequestExportLoginToken obj)
    {
        await apiAppService.ValidateAuthAppAsync(obj.ApiId, obj.ApiHash, checkPublishedFlood: true);

        var now = DateTime.UtcNow.ToTimestamp();
        var keyAuthKeyId = input.PermAuthKeyId != 0 ? input.PermAuthKeyId : input.AuthKeyId;
        var loginToken = await loginTokenStore.ConsumeByAuthKeyIdAsync(keyAuthKeyId);
        if (loginToken != null && (loginToken.ExpireDate == 0 || loginToken.ExpireDate >= now))
        {
            await authKeyBindingGuard.EnsureActiveAsync(loginToken.SourcePermAuthKeyId, loginToken.UserId);
            var thisDcId = options?.CurrentValue.ThisDcId ?? 0;
            if (loginToken.DcId > 0 && thisDcId > 0 && loginToken.DcId != thisDcId)
            {
                // Re-store token so target DC can import it via auth.importLoginToken.
                var remainingSeconds = loginToken.ExpireDate > now ? loginToken.ExpireDate - now : MyTelegramConsts.QrCodeExpireSeconds;
                await loginTokenStore.StoreAcceptedTokenAsync(loginToken, TimeSpan.FromSeconds(remainingSeconds));
                return new TLoginTokenMigrateTo
                {
                    DcId = loginToken.DcId,
                    Token = loginToken.Token
                };
            }

            var userId = loginToken.UserId;
            await authKeyBindingGuard.EnsureAlternativeLoginAsync(input.PermAuthKeyId, userId);
            var userReadModel = await userAppService.GetAsync(userId);
            var hasPassword = (userReadModel?.HasPassword ?? false) || await twoFactorService.HasPasswordAsync(userId);
            if (hasPassword)
            {
                await authKeyBindingGuard.BeginPasswordLoginAsync(input.PermAuthKeyId, userId);
                await eventBus.PublishAsync(new UserSignInSuccessEvent(
                    input.ReqMsgId,
                    input.AuthKeyId,
                    input.PermAuthKeyId,
                    userId,
                    PasswordState.WaitingForVerify,
                    true));
                RpcErrors.RpcErrors401.SessionPasswordNeeded.ThrowRpcError();
                return null!;
            }

            await authKeyBindingGuard.ClaimVerifiedOwnershipAsync(input.PermAuthKeyId, userId);
            await eventBus.PublishAsync(new BindUserIdToSessionEvent(userId, input.AuthKeyId, input.PermAuthKeyId, input.AccessHashKeyId));
            await eventBus.PublishAsync(new UserSignInSuccessEvent(input.ReqMsgId, input.AuthKeyId, input.PermAuthKeyId, userId, PasswordState.None));

            var photos = await photoAppService.GetPhotosAsync(userReadModel);
            TUser? user = userReadModel == null ? null : userConverterService.ToUser(input, userReadModel, photos);
            if (user != null)
            {
                user.Self = true;
            }

            return new TLoginTokenSuccess
            {
                Authorization = layeredService.GetConverter(input.Layer).CreateAuthorization(user)
            };
        }

        var token = RandomNumberGenerator.GetBytes(32);
        var expireDate = DateTime.UtcNow.AddSeconds(MyTelegramConsts.QrCodeExpireSeconds).ToTimestamp();
        var qrCodeId = QrCodeId.Create(BitConverter.ToString(token));
        var command = new ExportLoginTokenCommand(
            qrCodeId,
            input.ToRequestInfo(),
            input.AuthKeyId,
            input.PermAuthKeyId,
            token,
            expireDate,
            obj.ExceptIds.ToList());
        await commandBus.PublishAsync(command);
        return null!;
    }
}
