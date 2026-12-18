using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Messenger.Services.Auth;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

internal sealed class CheckPasswordHandler(
    StackExchange.Redis.IConnectionMultiplexer redis,
    ITwoFactorService twoFactorService,
    IUserAppService userAppService,
    ILayeredService<IAuthorizationConverter> layeredService,
    IUserConverterService userConverterService,
    IPhotoAppService photoAppService,
    IEventBus eventBus,
    IAuthKeyBindingGuard authKeyBindingGuard)
    : RpcResultObjectHandler<MyTelegram.Schema.Auth.RequestCheckPassword, MyTelegram.Schema.Auth.IAuthorization>
{
    protected override async Task<MyTelegram.Schema.Auth.IAuthorization> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Auth.RequestCheckPassword obj)
    {
        if (obj.Password is not TInputCheckPasswordSRP srp)
            RpcErrors.RpcErrors400.PasswordHashInvalid.ThrowRpcError();

        srp = (TInputCheckPasswordSRP)obj.Password;
        var userId = await twoFactorService.GetUserIdBySrpIdAsync(srp.SrpId);
        if (userId == null)
            RpcErrors.RpcErrors400.SrpIdInvalid.ThrowRpcError();

        // During login the transport may still carry the previous account context (or
        // no account context for a fresh auth key). The SRP session is scoped to the
        // destination account, and the binding guard prevents an active key from moving
        // to a different account. Do not reject a valid login solely on stale context.
        await authKeyBindingGuard.EnsurePasswordContextAsync(input.PermAuthKeyId, userId.Value, requirePending: true);
        await LoginAttemptLimit.CheckAsync(redis, input.PermAuthKeyId, "password", 5, 60);
        await LoginAttemptLimit.CheckAsync(redis, userId.Value, "account-password", 10, 600);
        var ok = await twoFactorService.VerifySrpAsync(userId!.Value, srp.SrpId, srp.A.ToArray(), srp.M1.ToArray());
        if (!ok)
            RpcErrors.RpcErrors400.PasswordHashInvalid.ThrowRpcError();

        var userReadModel = await userAppService.GetAsync(userId.Value);
        if (userReadModel == null || userReadModel.IsDeleted == true)
            RpcErrors.RpcErrors400.PasswordHashInvalid.ThrowRpcError();

        await authKeyBindingGuard.ConsumePasswordLoginAsync(input.PermAuthKeyId, userReadModel.UserId);
        await authKeyBindingGuard.ClaimVerifiedOwnershipAsync(input.PermAuthKeyId, userReadModel.UserId);
        await eventBus.PublishAsync(new BindUserIdToSessionEvent(userReadModel.UserId, input.AuthKeyId, input.PermAuthKeyId, input.AccessHashKeyId));
        await eventBus.PublishAsync(new UserSignInSuccessEvent(input.ReqMsgId, input.AuthKeyId, input.PermAuthKeyId, userReadModel.UserId, PasswordState.None));

        var photos = await photoAppService.GetPhotosAsync(userReadModel);
        var user = userConverterService.ToUser(input, userReadModel, photos);
        user.Self = true;
        return layeredService.GetConverter(input.Layer).CreateAuthorization(user);
    }
}
