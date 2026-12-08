using MyTelegram.Messenger.Services.ApiApps;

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
    IWebTokenAuthCacheHelper webTokenAuthCacheHelper,
    IEventBus eventBus,
    IUserAppService userAppService,
    ILayeredService<IAuthorizationConverter> layeredService,
    IUserConverterService userConverterService,
    IPhotoAppService photoAppService,
    IApiAppService apiAppService) : RpcResultObjectHandler<MyTelegram.Schema.Auth.RequestImportWebTokenAuthorization, MyTelegram.Schema.Auth.IAuthorization>
{
    protected override async Task<MyTelegram.Schema.Auth.IAuthorization> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Auth.RequestImportWebTokenAuthorization obj)
    {
        // 1. Validate the (api_id, api_hash) pair against the api_apps registry.
        await apiAppService.ValidateAuthAppAsync(obj.ApiId, obj.ApiHash, checkPublishedFlood: false);

        // 2. Resolve the web auth token to the authorized account.
        if (!webTokenAuthCacheHelper.TryGetValue(obj.WebAuthToken, out var webTokenItem) ||
            webTokenItem == null ||
            (webTokenItem.ApiId > 0 && webTokenItem.ApiId != obj.ApiId))
        {
            RpcErrors.RpcErrors400.AuthTokenInvalid.ThrowRpcError();
            return null!;
        }

        // 3. Bind the resolved user to the current session and build the authorization
        //    (Requirement 6.1), mirroring ImportLoginTokenHandler.
        var userId = webTokenItem.UserId;
        await eventBus.PublishAsync(new BindUserIdToSessionEvent(userId, input.AuthKeyId, input.PermAuthKeyId, input.AccessHashKeyId));
        var userReadModel = await userAppService.GetAsync(userId);
        var photos = await photoAppService.GetPhotosAsync(userReadModel);
        ILayeredUser? user = userReadModel == null ? null : userConverterService.ToUser(input, userReadModel, photos);
        return layeredService.GetConverter(input.Layer).CreateAuthorization(user);
    }
}
