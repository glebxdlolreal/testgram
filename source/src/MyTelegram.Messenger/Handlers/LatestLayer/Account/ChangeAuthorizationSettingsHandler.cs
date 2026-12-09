using MyTelegram.Domain.Aggregates.Device;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Change settings related to a session.
/// Possible errors
/// Code Type Description
/// 400 HASH_INVALID The provided hash is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.changeAuthorizationSettings"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ChangeAuthorizationSettingsHandler(
    IQueryProcessor queryProcessor,
    ICommandBus commandBus)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestChangeAuthorizationSettings, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestChangeAuthorizationSettings obj)
    {
        IDeviceReadModel? device;
        if (obj.Hash == 0)
        {
            device = await queryProcessor.ProcessAsync(new GetDeviceByAuthKeyIdQuery(input.PermAuthKeyId));
        }
        else
        {
            device = await queryProcessor.ProcessAsync(new GetDeviceByHashQuery(input.UserId, obj.Hash));
        }

        if (device == null || !device.IsActive || device.UserId != input.UserId)
        {
            RpcErrors.RpcErrors400.HashInvalid.ThrowRpcError();
        }

        await commandBus.PublishAsync(new UpdateAuthorizationSettingsCommand(
            DeviceId.Create(device!.PermAuthKeyId),
            obj.Confirmed ? true : null,
            obj.EncryptedRequestsDisabled,
            obj.CallRequestsDisabled));

        return new TBoolTrue();
    }
}
