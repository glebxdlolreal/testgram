namespace MyTelegram.Messenger.CommandServer.DomainEventHandlers;
public class AllDomainEventsHandler(
    IEventBus eventBus,
    IDomainEventMessageFactory domainEventMessageFactory,
    IMessageQueueProcessor<IDomainEvent> domainEventMessageQueueProcessor,
    ILogger<AllDomainEventsHandler> logger)
    : ISubscribeSynchronousToAll
{
    public async Task HandleAsync(IReadOnlyCollection<IDomainEvent> domainEvents, CancellationToken cancellationToken)
    {
        foreach (var domainEvent in domainEvents)
        {
            var aggregateEvent = domainEvent.GetAggregateEvent();
            long queueKey = 0;
            if (aggregateEvent is IHasRequestInfo requestInfo)
            {
                queueKey = requestInfo.RequestInfo.PermAuthKeyId != 0
                    ? requestInfo.RequestInfo.PermAuthKeyId
                    : requestInfo.RequestInfo.UserId;
                var totalMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - requestInfo.RequestInfo.Date;
                if (totalMilliseconds > 500)
                {
                    logger.LogDebug("Process domain event '{DomainEvent}' is too slow, timespan: {Timespan}ms, reqMsgId: {ReqMsgId}",
                        domainEvent.GetAggregateEvent().GetType().Name,
                        totalMilliseconds,
                        requestInfo.RequestInfo.ReqMsgId);
                }
            }

            if (queueKey == 0)
            {
                queueKey = ((uint)StringComparer.Ordinal.GetHashCode(domainEvent.GetIdentity().Value) % 128) + 1;
            }

            domainEventMessageQueueProcessor.Enqueue(domainEvent, queueKey);
            var message = domainEventMessageFactory.CreateDomainEventMessage(domainEvent);
            await eventBus.PublishAsync(message);
        }
    }
}