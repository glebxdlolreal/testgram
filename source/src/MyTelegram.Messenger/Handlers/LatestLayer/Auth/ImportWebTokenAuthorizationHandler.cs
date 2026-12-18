using MyTelegram.Messenger.Services.ApiApps;
using MyTelegram.Messenger.Services.Auth;
using MyTelegram.Messenger.Services.TwoFactor;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>
/// Login by importing an authorization token
/// Possible errors
/// Code Type Description
/// 400 API_ID_INVALID API ID invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/auth.importWebTokenAuthorization"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class ImportWebTokenAuthorizationHandler(
    IWebTokenAuthStore webTokenAuthStore,
    ITwoFactorService twoFactorService,
    IEventBus eventBus,
    IUserAppService userAppService,
    ILayeredService<IAuthorizationConverter> layeredService,
    IUserConverterService userConverterService,
    IPhotoAppService photoAppService,
    IApiAppService apiAppService,
    IAuthKeyBindingGuard authKeyBindingGuard)
    : RpcResultObjectHandler<MyTelegram.Schema.Auth.RequestImportWebTokenAuthorization, MyTelegram.Schema.Auth.IAuthorization>
{
    protected override async Task<MyTelegram.Schema.Auth.IAuthorization> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Auth.RequestImportWebTokenAuthorization obj)
    {
        // 1. Validate the (api_id, api_hash) pair against the api_apps registry.
        await apiAppService.ValidateAuthAppAsync(obj.ApiId, obj.ApiHash, checkPublishedFlood: false);

        if (string.IsNullOrWhiteSpace(obj.WebAuthToken))
        {
            RpcErrors.RpcErrors400.AuthTokenInvalid.ThrowRpcError();
        }

        // 2. Atomically consume the single-use Redis-backed web auth token.
        var webTokenItem = await webTokenAuthStore.ConsumeAsync(obj.WebAuthToken);
        if (webTokenItem == null || (webTokenItem.ApiId > 0 && webTokenItem.ApiId != obj.ApiId))
        {
            RpcErrors.RpcErrors400.AuthTokenInvalid.ThrowRpcError();
            return null!;
        }

        if (webTokenItem.ExpiresAtUnix > 0 && webTokenItem.ExpiresAtUnix < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
        {
            RpcErrors.RpcErrors400.AuthTokenExpired.ThrowRpcError();
            return null!;
        }

        var userId = webTokenItem.UserId;
        var userReadModel = await userAppService.GetAsync(userId);
        if (userReadModel is { IsDeleted: true })
        {
            RpcErrors.RpcErrors400.AuthTokenInvalid.ThrowRpcError();
            return null!;
        }

        await authKeyBindingGuard.EnsureAlternativeLoginAsync(input.PermAuthKeyId, userId);

        // 3. Enforce 2FA before granting session authorization.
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
        // 4. Bind the resolved user to the current session and notify SignInSuccess.
        await eventBus.PublishAsync(new BindUserIdToSessionEvent(userId, input.AuthKeyId, input.PermAuthKeyId, input.AccessHashKeyId));
        await eventBus.PublishAsync(new UserSignInSuccessEvent(input.ReqMsgId, input.AuthKeyId, input.PermAuthKeyId, userId, PasswordState.None));

        var photos = await photoAppService.GetPhotosAsync(userReadModel);
        TUser? user = userReadModel == null ? null : userConverterService.ToUser(input, userReadModel, photos);
        if (user != null)
        {
            user.Self = true;
        }

        return layeredService.GetConverter(input.Layer).CreateAuthorization(user);
    }
}
