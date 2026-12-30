using MyTelegram.Messenger.Services.Auth;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>See https://corefork.telegram.org/method/auth.cancelWebTokenAuthorization</summary>
internal sealed class CancelWebTokenAuthorizationHandler(IWebTokenAuthStore tokens)
    : RpcResultObjectHandler<RequestCancelWebTokenAuthorization, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestCancelWebTokenAuthorization obj)
    {
        if (!await tokens.CancelAsync(obj.WebAuthToken, input.UserId))
            RpcErrors.RpcErrors400.AuthTokenInvalid.ThrowRpcError();
        return new TBoolTrue();
    }
}
