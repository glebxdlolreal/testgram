using MyTelegram.Messenger.Services.AppConfig;
using AuthApi = MyTelegram.Schema.Auth;

namespace MyTelegram.Messenger.Services.Auth;

/// <summary>Revalidate the transport identity when a decoded RPC actually executes.</summary>
public sealed class SessionAuthorizationPolicy(IAuthKeyBindingGuard guard, RpcFeaturePolicy features)
    : IRpcFeaturePolicy
{
    public async ValueTask CheckAsync(IRequestInput input, IObject request)
    {
        var inner = request;
        while (inner is IHasSubQuery wrapper)
            inner = wrapper.Query;

        // The transport may retain the previous user while completing a fresh login.
        // These methods either have no account access or enforce login proofs themselves.
        if (input.UserId != 0 && inner is MyTelegram.Schema.Account.RequestGetPassword)
            await guard.EnsurePasswordContextAsync(input.PermAuthKeyId, input.UserId, requirePending: false);
        else if (input.UserId != 0 && inner is not (AuthApi.RequestSendCode or AuthApi.RequestSignIn
            or AuthApi.RequestResendCode or AuthApi.RequestCancelCode or AuthApi.RequestCheckPassword))
            await guard.EnsureActiveAsync(input.PermAuthKeyId, input.UserId);

        await features.CheckAsync(input, request);
    }
}
