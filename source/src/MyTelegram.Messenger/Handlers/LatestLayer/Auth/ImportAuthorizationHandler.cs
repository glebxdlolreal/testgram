using System.Security.Cryptography;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>
/// Logs in a user using a key transmitted from his native data-center.
/// Possible errors
/// Code Type Description
/// 400 AUTH_BYTES_INVALID The provided authorization is invalid.
/// 400 USER_ID_INVALID The provided user ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/auth.importAuthorization"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class ImportAuthorizationHandler(
    IHashHelper hashHelper,
    ICacheManager<AuthorizationCacheItem> cacheManager,
    IEventBus eventBus,
    IUserAppService userAppService,
    ILayeredService<IAuthorizationConverter> layeredService,
    IUserConverterService userConverterService,
    IPhotoAppService photoAppService,
    ILogger<ImportAuthorizationHandler> logger,
    IOptionsMonitor<MyTelegramMessengerServerOptions>? options = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Auth.RequestImportAuthorization, MyTelegram.Schema.Auth.IAuthorization>
{
    protected override async Task<MyTelegram.Schema.Auth.IAuthorization> HandleCoreAsync(
        IRequestInput input,
        RequestImportAuthorization obj)
    {
        if (obj.Bytes.Length == 0)
        {
            RpcErrors.RpcErrors400.AuthBytesInvalid.ThrowRpcError();
        }

        var keyBytes = SHA1.HashData(obj.Bytes.Span);
        var key = BitConverter.ToString(keyBytes).Replace("-", string.Empty);
        var cacheKey = AuthorizationCacheItem.GetCacheKey(key);
        var cachedAuthItem = await cacheManager.GetAsync(cacheKey);
        if (cachedAuthItem == null)
        {
            RpcErrors.RpcErrors400.AuthBytesInvalid.ThrowRpcError();
        }

        // Verify DC binding when exported with an explicit target DcId.
        var thisDcId = options?.CurrentValue.ThisDcId ?? 0;
        if (cachedAuthItem!.DcId > 0 && thisDcId > 0 && cachedAuthItem.DcId != thisDcId)
        {
            logger.LogWarning("Rejected cross-DC authorization import: expected DC {ExpectedDcId}, current DC {ThisDcId}",
                cachedAuthItem.DcId, thisDcId);
            RpcErrors.RpcErrors400.AuthBytesInvalid.ThrowRpcError();
        }

        var userId = cachedAuthItem.UserId;
        if (userId != obj.Id)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        // Single-use: consume the exact Redis cacheKey so exported auth bytes cannot be replayed.
        await cacheManager.RemoveAsync(cacheKey);

        var userReadModel = await userAppService.GetAsync(userId);
        if (userReadModel == null || userReadModel.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        await eventBus.PublishAsync(new BindUserIdToSessionEvent(
            userReadModel!.UserId,
            input.AuthKeyId,
            input.PermAuthKeyId,
            cachedAuthItem.AccessHashKeyId));
        await eventBus.PublishAsync(new UserSignInSuccessEvent(
            input.ReqMsgId,
            input.AuthKeyId,
            input.PermAuthKeyId,
            userReadModel.UserId,
            PasswordState.None));

        var photos = await photoAppService.GetPhotosAsync(userReadModel);
        ILayeredUser user = userConverterService.ToUser(input, userReadModel, photos, layer: input.Layer);
        user.Self = true;
        return layeredService.GetConverter(input.Layer).CreateAuthorization(user);
    }
}
