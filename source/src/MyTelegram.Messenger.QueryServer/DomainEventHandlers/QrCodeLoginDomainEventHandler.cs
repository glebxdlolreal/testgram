using Microsoft.Extensions.Options;
using MyTelegram.Messenger.Services.Auth;

namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

public class QrCodeLoginDomainEventHandler(
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IAckCacheService ackCacheService,
    IQueryProcessor queryProcessor,
    ILayeredService<IAuthorizationConverter> authorizationLayeredService,
    ILoginTokenStore loginTokenStore,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    ILogger<QrCodeLoginDomainEventHandler> logger)
    : DomainEventHandlerBase(objectMessageSender,
            commandBus,
            idGenerator,
            ackCacheService),
        ISubscribeSynchronousTo<QrCodeAggregate, QrCodeId, QrCodeLoginTokenExportedEvent>,
        ISubscribeSynchronousTo<QrCodeAggregate, QrCodeId, LoginTokenAcceptedEvent>
{
    private readonly IObjectMessageSender _objectMessageSender = objectMessageSender;

    public async Task HandleAsync(IDomainEvent<QrCodeAggregate, QrCodeId, LoginTokenAcceptedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        // Populate the distributed token store before pushing updateLoginToken so the waiting client's
        // second auth.exportLoginToken call cannot race ahead of CommandServer's handler.
        var ttlSeconds = Math.Max(MyTelegramConsts.QrCodeExpireSeconds, 60);
        var expireDate = DateTime.UtcNow.AddSeconds(ttlSeconds).ToTimestamp();
        var keyAuthKeyId = domainEvent.AggregateEvent.QrCodeLoginRequestPermAuthKeyId != 0
            ? domainEvent.AggregateEvent.QrCodeLoginRequestPermAuthKeyId
            : domainEvent.AggregateEvent.QrCodeLoginRequestTempAuthKeyId;
        var item = new LoginTokenCacheItem(
            keyAuthKeyId,
            domainEvent.AggregateEvent.UserId,
            domainEvent.AggregateEvent.Token,
            expireDate,
            options.CurrentValue.ThisDcId,
            domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId);
        await loginTokenStore.StoreAcceptedTokenAsync(item, TimeSpan.FromSeconds(ttlSeconds), cancellationToken);

        var deviceReadModel = await queryProcessor
            .ProcessAsync(new GetDeviceByAuthKeyIdQuery(domainEvent.AggregateEvent.QrCodeLoginRequestPermAuthKeyId), cancellationToken);

        MyTelegram.Schema.IAuthorization authorization;
        if (deviceReadModel == null)
        {
            logger.LogWarning(
                "Get device info failed, permAuthKeyId: {PermAuthKeyId:x2}",
                domainEvent.AggregateEvent.QrCodeLoginRequestPermAuthKeyId);
            var now = DateTime.UtcNow.ToTimestamp();
            authorization = new MyTelegram.Schema.TAuthorization
            {
                DeviceModel = string.Empty,
                Platform = string.Empty,
                SystemVersion = string.Empty,
                AppName = string.Empty,
                AppVersion = string.Empty,
                DateCreated = now,
                DateActive = now,
                Ip = string.Empty,
                Country = string.Empty,
                Region = string.Empty
            };
        }
        else
        {
            authorization = authorizationLayeredService
                .GetConverter(Layers.LayerLatest)
                .ToAuthorization(deviceReadModel);
        }

        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, authorization);

        var updateShortForLoginWithTokenRequestOwner =
            new TUpdateShort { Date = DateTime.UtcNow.ToTimestamp(), Update = new TUpdateLoginToken() };

        await _objectMessageSender
            .PushSessionMessageToAuthKeyIdAsync(domainEvent.AggregateEvent.QrCodeLoginRequestTempAuthKeyId,
                updateShortForLoginWithTokenRequestOwner);
    }

    public async Task HandleAsync(
        IDomainEvent<QrCodeAggregate, QrCodeId, QrCodeLoginTokenExportedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var r = new TLoginToken
        {
            Token = domainEvent.AggregateEvent.Token,
            Expires = domainEvent.AggregateEvent.ExpireDate
        };

        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, r);
    }
}
