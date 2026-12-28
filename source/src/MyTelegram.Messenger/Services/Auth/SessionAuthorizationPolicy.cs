using MyTelegram.Messenger.Services.AppConfig;
using AuthApi = MyTelegram.Schema.Auth;
using HelpApi = MyTelegram.Schema.Help;
using LangpackApi = MyTelegram.Schema.Langpack;

namespace MyTelegram.Messenger.Services.Auth;

/// <summary>Revalidate the transport identity when a decoded RPC actually executes.</summary>
public sealed class SessionAuthorizationPolicy(IAuthKeyBindingGuard guard, RpcFeaturePolicy features)
    : IRpcFeaturePolicy, IRpcSessionGuard
{
    private const int QuarantinedImportRetrySeconds = 60;

    public async ValueTask CheckAsync(IRequestInput input, IObject request)
    {
        // A deferred request may have lost its binding since admission.
        await ValidateSessionAsync(input, request);
        await features.CheckAsync(input, request);
    }

    public async ValueTask<bool> ValidateSessionAsync(IRequestInput input, IObject request)
    {
        var inner = request;
        while (inner is IHasSubQuery wrapper)
        {
            if (inner is RequestInvokeWithBusinessConnection or RequestInvokeWithTakeout)
                break;
            inner = wrapper.Query;
        }

        // Android answers a 401 here by exporting and importing again without any delay, but it
        // waits out a flood error. The key itself is replaced on the next auth.bindTempAuthKey.
        if (inner is AuthApi.RequestImportAuthorization && await guard.IsQuarantinedAsync(input.PermAuthKeyId))
            RpcErrors.RpcErrors420.FloodWaitX.ThrowRpcError(QuarantinedImportRetrySeconds);

        // The transport may retain the previous user while completing a fresh login.
        // These methods either have no account access or enforce login proofs themselves.
        if (inner is AuthApi.RequestSendCode or AuthApi.LayerN.RequestSendCode or AuthApi.RequestSignIn or AuthApi.RequestResendCode
            or AuthApi.RequestSignUp or AuthApi.LayerN.RequestSignUp or AuthApi.RequestInitPasskeyLogin
            or AuthApi.RequestInitFirebasePnvLogin or AuthApi.RequestFinishFirebasePnvLogin or AuthApi.RequestFirebasePnvSignUp)
            await guard.EnsureLoginKeyAsync(input.PermAuthKeyId);
        else if (input.UserId != 0 && inner is MyTelegram.Schema.Account.RequestGetPassword)
            await guard.EnsurePasswordContextAsync(input.PermAuthKeyId, input.UserId, requirePending: false);
        // GetConfig checks ownership separately before adding the account's default reaction.
        else if (input.UserId != 0 && inner is not (AuthApi.RequestCancelCode or AuthApi.RequestCheckPassword
            or HelpApi.RequestGetConfig or HelpApi.RequestGetCountriesList or HelpApi.RequestGetNearestDc
            or LangpackApi.RequestGetLanguages or LangpackApi.RequestGetStrings or RequestRpcDropAnswer))
        {
            await guard.EnsureActiveAsync(input.PermAuthKeyId, input.UserId);
            return true;
        }

        return false;
    }
}
