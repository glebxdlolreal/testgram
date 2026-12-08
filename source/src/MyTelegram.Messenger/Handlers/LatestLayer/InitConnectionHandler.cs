using MyTelegram.Messenger.Services.ApiApps;

namespace MyTelegram.Messenger.Handlers;
/// <summary>
/// Initialize connection
/// Possible errors
/// Code Type Description
/// 400 CONNECTION_API_ID_INVALID The provided API id is invalid.
/// 400 CONNECTION_APP_VERSION_EMPTY App version is empty.
/// 400 CONNECTION_LAYER_INVALID Layer invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/initConnection"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✔]
/// </remarks>
internal sealed class InitConnectionHandler(
    IHandlerHelper handlerHelper,
    IApiAppService apiAppService) : BaseObjectHandler<MyTelegram.Schema.RequestInitConnection, IObject>
{
    protected override async Task<IObject> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.RequestInitConnection obj)
    {
        await apiAppService.ValidateConnectionApiIdAsync(obj.ApiId);
        if (string.IsNullOrWhiteSpace(obj.AppVersion))
        {
            RpcErrors.RpcErrors400.ConnectionAppVersionEmpty.ThrowRpcError();
        }

        // initConnection is normally unwrapped at the session decode layer (layer/connection
        // parameters are lifted there), so this handler is not reached on the normal path.
        // If any path ever dispatches it, act as a transparent pass-through: execute the inner
        // query when present, otherwise there is nothing to run.
        if (obj.Query is null)
        {
            return null!;
        }

        return await SubQueryExecutor.ExecuteInnerAsync(handlerHelper, input, obj.Query);
    }
}
