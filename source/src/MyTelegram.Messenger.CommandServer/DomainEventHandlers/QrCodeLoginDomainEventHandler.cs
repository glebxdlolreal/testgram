using MyTelegram.Messenger.Services.Auth;

namespace MyTelegram.Messenger.CommandServer.DomainEventHandlers;

public class QrCodeLoginDomainEventHandler(
    ILoginTokenStore loginTokenStore,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options)
    : ISubscribeSynchronousTo<QrCodeAggregate, QrCodeId, LoginTokenAcceptedEvent>
{
    public async Task HandleAsync(IDomainEvent<QrCodeAggregate, QrCodeId, LoginTokenAcceptedEvent> domainEvent, CancellationToken cancellationToken)
    {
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
    }
}
