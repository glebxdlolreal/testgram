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
            if (aggregateEvent is IHasRequestInfo requestInfo)
            {
                var totalMilliseconds = RequestTimingHelper.GetElapsedMilliseconds(requestInfo.RequestInfo.Date);
                if (totalMilliseconds > 500)
                {
                    logger.LogDebug("Process domain event '{DomainEvent}' is too slow, timespan: {Timespan}ms, reqMsgId: {ReqMsgId}",
                        aggregateEvent.GetType().Name,
                        totalMilliseconds,
                        requestInfo.RequestInfo.ReqMsgId);
                }
            }

            var partitionKey = ResolvePartitionKey(domainEvent, aggregateEvent);
            var queueKey = partitionKey != 0
                ? partitionKey
                : ((uint)StringComparer.Ordinal.GetHashCode(domainEvent.GetIdentity().Value) % 128) + 1;

            domainEventMessageQueueProcessor.Enqueue(domainEvent, queueKey);
            var message = domainEventMessageFactory.CreateDomainEventMessage(domainEvent);
            await eventBus.PublishAsync(message, partitionKey);
        }
    }

    private static long ResolvePartitionKey(IDomainEvent domainEvent, IAggregateEvent aggregateEvent)
    {
        var key = aggregateEvent switch
        {
            SendOutboxMessageCompletedSagaEvent e when e.MessageItems.Count > 0 => e.MessageItem.OwnerPeer.PeerId,
            ReceiveInboxMessageCompletedSagaEvent e when e.MessageItems.Count > 0 => e.MessageItem.OwnerPeer.PeerId,
            OutboxMessageEditCompletedSagaEvent e => e.NewMessageItem.OwnerPeer.PeerId,
            InboxMessageEditCompletedSagaEvent e => e.NewMessageItem.OwnerPeer.PeerId,
            DeleteChannelMessagesCompletedSagaEvent e => e.ChannelId,
            MessagePinnedUpdatedSagaEvent e => e.OwnerPeerId,
            MessageUnpinnedSagaEvent e => e.OwnerPeerId,
            PtsUpdatedEvent e => e.PeerId,
            QtsUpdatedEvent e => e.PeerId,
            PtsGlobalSeqNoUpdatedEvent e => e.PeerId,
            PtsForAuthKeyIdUpdatedEvent e => e.PeerId,
            QtsForAuthKeyIdUpdatedEvent e => e.PeerId,
            IHasRequestInfo r => r.RequestInfo.UserId != 0 ? r.RequestInfo.UserId : r.RequestInfo.PermAuthKeyId,
            _ => 0L
        };

        if (key != 0)
        {
            return key;
        }

        return StringComparer.Ordinal.GetHashCode(domainEvent.GetIdentity().Value);
    }
}