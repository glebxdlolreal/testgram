using Microsoft.Extensions.DependencyInjection;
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
internal sealed class ChangeAuthorizationSettingsHandler
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestChangeAuthorizationSettings, IBool>
{
    private readonly IQueryProcessor _queryProcessor;
    private readonly ICommandBus _commandBus;
    private readonly IObjectMessageSender? _objectMessageSender;

    [ActivatorUtilitiesConstructor]
    public ChangeAuthorizationSettingsHandler(
        IQueryProcessor queryProcessor,
        ICommandBus commandBus,
        IObjectMessageSender? objectMessageSender = null)
    {
        _queryProcessor = queryProcessor;
        _commandBus = commandBus;
        _objectMessageSender = objectMessageSender;
    }

    public ChangeAuthorizationSettingsHandler(
        IQueryProcessor queryProcessor,
        ICommandBus commandBus)
        : this(queryProcessor, commandBus, null)
    {
    }

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestChangeAuthorizationSettings obj)
    {
        IDeviceReadModel? device;
        if (obj.Hash == 0)
        {
            device = await _queryProcessor.ProcessAsync(new GetDeviceByAuthKeyIdQuery(input.PermAuthKeyId));
        }
        else
        {
            device = await _queryProcessor.ProcessAsync(new GetDeviceByHashQuery(input.UserId, obj.Hash));
        }

        if (device == null || !device.IsActive || device.UserId != input.UserId)
        {
            RpcErrors.RpcErrors400.HashInvalid.ThrowRpcError();
        }

        await _commandBus.PublishAsync(new UpdateAuthorizationSettingsCommand(
            DeviceId.Create(device!.PermAuthKeyId),
            obj.Confirmed ? true : null,
            obj.EncryptedRequestsDisabled,
            obj.CallRequestsDisabled));

        // call_requests_disabled is exposed per session via help.getAppConfig; notify the affected
        // session with updateConfig so it refreshes its cached appConfig immediately.
        if (obj.CallRequestsDisabled.HasValue && _objectMessageSender != null)
        {
            await _objectMessageSender.PushMessageToPeerAsync(
                new Peer(PeerType.User, input.UserId),
                new TUpdates
                {
                    Updates = new TVector<IUpdate>(new TUpdateConfig()),
                    Users = [],
                    Chats = [],
                    Date = CurrentDate,
                    Seq = 0
                },
                onlySendToThisAuthKeyId: device.PermAuthKeyId);
        }

        return new TBoolTrue();
    }
}
