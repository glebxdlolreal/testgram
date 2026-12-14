using MyTelegram.Domain.Aggregates.Device;
using MyTelegram.Messenger.Services.Auth;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Log out an active <a href="https://corefork.telegram.org/api/auth">authorized session</a> by its hash
/// Possible errors
/// Code Type Description
/// 406 FRESH_RESET_AUTHORISATION_FORBIDDEN You can't logout other sessions if less than 24 hours have passed since you logged on the current session.
/// 400 HASH_INVALID The provided hash is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.resetAuthorization"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ResetAuthorizationHandler(
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IObjectMessageSender messageSender,
    ILogger<ResetAuthorizationHandler> logger,
    IEventBus eventBus, MyTelegram.Messenger.Services.Push.PushRegistrationService? registrations = null,
    ISessionFreshnessChecker? freshnessChecker = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestResetAuthorization, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestResetAuthorization obj)
    {
        if (freshnessChecker != null)
        {
            await freshnessChecker.EnsureFreshForResetAuthorizationAsync(input);
        }

        var deviceReadModel = await queryProcessor.ProcessAsync(new GetDeviceByHashQuery(input.UserId, obj.Hash));
        if (deviceReadModel == null || deviceReadModel.PermAuthKeyId == input.PermAuthKeyId)
        {
            logger.LogWarning("Cannot find target device data, userId: {UserId}, hash: {Hash}", input.UserId, obj.Hash);
            RpcErrors.RpcErrors400.HashInvalid.ThrowRpcError();
        }

        await eventBus.PublishAsync(new UnRegisterAuthKeyEvent(deviceReadModel!.PermAuthKeyId, input.UserId));
        var command = new UnRegisterDeviceForAuthKeyCommand(
            DeviceId.Create(deviceReadModel.PermAuthKeyId),
            deviceReadModel.PermAuthKeyId,
            deviceReadModel.TempAuthKeyId);
        await commandBus.PublishAsync(command);
        if (registrations != null) await registrations.RemoveAsync(input, [deviceReadModel.PermAuthKeyId]);

        return new TBoolTrue();
    }
}
