using MyTelegram.Domain.Aggregates.Device;

using MyTelegram.Messenger.Services.Auth;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;
/// <summary>
/// Terminates all user's authorized sessions except for the current one.After calling this method it is necessary to reregister the current device using the method <a href="https://corefork.telegram.org/method/account.registerDevice">account.registerDevice</a>
/// <para><c>See <a href="https://corefork.telegram.org/method/auth.resetAuthorizations"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ResetAuthorizationsHandler(ISessionFreshnessChecker freshnessChecker, IQueryProcessor queryProcessor, ICommandBus commandBus, IEventBus eventBus, MyTelegram.Messenger.Services.Push.PushRegistrationService? registrations = null) : RpcResultObjectHandler<MyTelegram.Schema.Auth.RequestResetAuthorizations, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestResetAuthorizations obj)
    {
        await freshnessChecker.EnsureFreshForResetAuthorizationAsync(input);
        var deviceReadModels = await queryProcessor.ProcessAsync(new GetDeviceByUserIdQuery(input.UserId));
        List<long> revokedPermAuthKeyIds = [];
        foreach (var deviceReadModel in deviceReadModels)
        {
            if (deviceReadModel.PermAuthKeyId != input.PermAuthKeyId)
            {
                var command = new UnRegisterDeviceForAuthKeyCommand(DeviceId.Create(deviceReadModel.PermAuthKeyId), deviceReadModel.PermAuthKeyId, deviceReadModel.TempAuthKeyId);
                await commandBus.PublishAsync(command);
                revokedPermAuthKeyIds.Add(deviceReadModel.PermAuthKeyId);
            }
        }

        await eventBus.PublishAsync(new SessionRevokedEvent(input.PermAuthKeyId, input.UserId, revokedPermAuthKeyIds));
        if (registrations != null) await registrations.RemoveAsync(input, revokedPermAuthKeyIds);
        return new TBoolTrue();
    }
}