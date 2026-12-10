namespace MyTelegram.EventBus;

public interface IEventBus
{
    Task PublishAsync<TEventData>(TEventData eventData, string? eventType = null) where TEventData : class;

    Task PublishAsync<TEventData>(TEventData eventData, long? partitionKey, string? eventType = null) where TEventData : class
        => PublishAsync(eventData, eventType);
}