using MyTelegram.Messenger.Services.Auth;
using MyTelegram.Messenger.Services.TwoFactor;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>
/// Login using a redirected login token, generated in case of DC mismatch during <a href="https://corefork.telegram.org/api/qr-login">QR code login</a>.For more info, see <a href="https://corefork.telegram.org/api/qr-login">login via QR code</a>.
/// Possible errors
/// Code Type Description
/// 400 AUTH_TOKEN_ALREADY_ACCEPTED The specified auth token was already accepted.
/// 400 AUTH_TOKEN_EXPIRED The authorization token has expired.
/// 400 AUTH_TOKEN_INVALID The specified auth token is invalid.
/// 400 AUTH_TOKEN_INVALIDX The specified auth token is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/auth.importLoginToken"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class ImportLoginTokenHandler(
    ILoginTokenStore loginTokenStore,
    ITwoFactorService twoFactorService,
    IEventBus eventBus,
    IUserAppService userAppService,
    ILayeredService<IAuthorizationConverter> layeredService,
    IUserConverterService userConverterService,
    IPhotoAppService photoAppService,
    MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard authKeyBindingGuard,
    IOptionsMonitor<MyTelegramMessengerServerOptions>? options = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Auth.RequestImportLoginToken, MyTelegram.Schema.Auth.ILoginToken>
{
    protected override async Task<MyTelegram.Schema.Auth.ILoginToken> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Auth.RequestImportLoginToken obj)
    {
        if (obj.Token.Length == 0)
        {
            RpcErrors.RpcErrors400.AuthTokenInvalid.ThrowRpcError();
            return null!;
        }

        var loginToken = await loginTokenStore.ConsumeByTokenAsync(obj.Token);
        if (loginToken == null || !loginToken.Token.AsSpan().SequenceEqual(obj.Token.Span))
        {
            RpcErrors.RpcErrors400.AuthTokenInvalid.ThrowRpcError();
            return null!;
        }

        var now = DateTime.UtcNow.ToTimestamp();
        if (loginToken.ExpireDate > 0 && loginToken.ExpireDate < now)
        {
            RpcErrors.RpcErrors400.AuthTokenExpired.ThrowRpcError();
            return null!;
        }

        await authKeyBindingGuard.EnsureActiveAsync(loginToken.SourcePermAuthKeyId, loginToken.UserId);
        var thisDcId = options?.CurrentValue.ThisDcId ?? 0;
        if (loginToken.DcId > 0 && thisDcId > 0 && loginToken.DcId != thisDcId)
        {
            var remainingSeconds = loginToken.ExpireDate > now ? loginToken.ExpireDate - now : MyTelegramConsts.QrCodeExpireSeconds;
            await loginTokenStore.StoreAcceptedTokenAsync(loginToken, TimeSpan.FromSeconds(remainingSeconds));
            return new TLoginTokenMigrateTo
            {
                DcId = loginToken.DcId,
                Token = loginToken.Token
            };
        }

        var userId = loginToken.UserId;
        var userReadModel = await userAppService.GetAsync(userId);
        if (userReadModel is { IsDeleted: true })
        {
            RpcErrors.RpcErrors400.AuthTokenInvalid.ThrowRpcError();
            return null!;
        }

        await authKeyBindingGuard.EnsureAlternativeLoginAsync(input.PermAuthKeyId, userId);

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
}
