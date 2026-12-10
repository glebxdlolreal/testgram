namespace MyTelegram.EventBus.RabbitMQ;

/// <summary>
/// Resolves a deterministic FIFO partition key for inbound RabbitMQ deliveries so messages for
/// the same connection, session, user, or channel are always processed in broker order while
/// preserving full concurrency across distinct keys.
/// </summary>
public interface IRabbitMqPartitionKeyResolver
{
    long? ResolvePartitionKey(string routingKey, ReadOnlyMemory<byte> body);
}
