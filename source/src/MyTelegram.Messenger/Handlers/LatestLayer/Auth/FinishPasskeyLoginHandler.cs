using IAuthorization = MyTelegram.Schema.Auth.IAuthorization;
using Microsoft.Extensions.Logging;
using MyTelegram.Messenger.Services.Passkey;
using MyTelegram.Messenger.Services.TwoFactor;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

internal sealed class FinishPasskeyLoginHandler(
    IPasskeyService passkeyService,
    ITwoFactorService twoFactorService,
    IUserAppService userAppService,
    ILayeredService<IAuthorizationConverter> layeredService,
    IUserConverterService userConverterService,
    IPhotoAppService photoAppService,
    IEventBus eventBus,
    ILogger<FinishPasskeyLoginHandler> logger,
    MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard authKeyBindingGuard) : RpcResultObjectHandler<MyTelegram.Schema.Auth.RequestFinishPasskeyLogin, MyTelegram.Schema.Auth.IAuthorization>
{
    protected override async Task<MyTelegram.Schema.Auth.IAuthorization> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Auth.RequestFinishPasskeyLogin obj)
    {
        if (obj.Credential is not TInputPasskeyCredentialPublicKey cred || cred.Response is not TInputPasskeyResponseLogin response)
        {
            RpcErrors.RpcErrors400.CredentialInvalid.ThrowRpcError();
            return null!;
        }

        PasskeyLoginResult loginResult;
        try
        {
            var clientDataJson = PasskeyService.DecodeClientDataJson(response.ClientData.Data);
            var clientDataRaw = PasskeyService.DecodeClientDataBytes(response.ClientData.Data);

            loginResult = await passkeyService.VerifyLoginAsync(
                cred.Id,
                cred.RawId,
                clientDataJson,
                clientDataRaw,
                response.AuthenticatorData.ToArray(),
                response.Signature.ToArray(),
                response.UserHandle);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Passkey login verification failed");
            RpcErrors.RpcErrors400.CredentialInvalid.ThrowRpcError();
            return null!;
        }

        var passkey = loginResult.Passkey;
        var now = DateTime.UtcNow.ToTimestamp();
        await passkeyService.UpdateSignCountAsync(passkey.Id, loginResult.SignCount, now);

        var userReadModel = await userAppService.GetAsync(loginResult.UserId);
        if (userReadModel == null || userReadModel.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.CredentialInvalid.ThrowRpcError();
            return null!;
        }

        return await CompleteLoginAsync(input, userReadModel, authKeyBindingGuard, twoFactorService,
            eventBus, photoAppService, userConverterService, layeredService);
    }

    internal static async Task<IAuthorization> CompleteLoginAsync(IRequestInput input, IUserReadModel userReadModel,
        Services.Auth.IAuthKeyBindingGuard authKeyBindingGuard, ITwoFactorService twoFactorService, IEventBus eventBus,
        IPhotoAppService photoAppService, IUserConverterService userConverterService, ILayeredService<IAuthorizationConverter> layeredService)
    {
        await authKeyBindingGuard.EnsureAlternativeLoginAsync(input.PermAuthKeyId, userReadModel.UserId);
        var hasPassword = userReadModel.HasPassword || await twoFactorService.HasPasswordAsync(userReadModel.UserId);
        if (hasPassword)
        {
            await authKeyBindingGuard.BeginPasswordLoginAsync(input.PermAuthKeyId, userReadModel.UserId);
            await eventBus.PublishAsync(new UserSignInSuccessEvent(input.ReqMsgId, input.AuthKeyId, input.PermAuthKeyId, userReadModel.UserId, PasswordState.WaitingForVerify, true));
            RpcErrors.RpcErrors401.SessionPasswordNeeded.ThrowRpcError();
            return null!;
        }

        await authKeyBindingGuard.ClaimVerifiedOwnershipAsync(input.PermAuthKeyId, userReadModel.UserId);
        await eventBus.PublishAsync(new BindUserIdToSessionEvent(userReadModel.UserId, input.AuthKeyId, input.PermAuthKeyId, input.AccessHashKeyId));
        await eventBus.PublishAsync(new UserSignInSuccessEvent(input.ReqMsgId, input.AuthKeyId, input.PermAuthKeyId, userReadModel.UserId, PasswordState.None));

        var photos = await photoAppService.GetPhotosAsync(userReadModel);
        var user = userConverterService.ToUser(input, userReadModel, photos);
        user.Self = true;
        return layeredService.GetConverter(input.Layer).CreateAuthorization(user);
    }
}
