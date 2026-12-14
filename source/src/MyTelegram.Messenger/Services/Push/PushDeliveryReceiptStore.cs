using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Services.Push;

/// <summary>
/// Records the fact that a PUSH notification for a given message was delivered to and acknowledged by the
/// client, as reported via <c>messages.reportMessagesDelivery</c> (see
/// <a href="https://corefork.telegram.org/api/push-updates">Handling PUSH-notifications</a>).
/// <para>
/// Delivery reports are scoped to the recipient, peer and message for 24 hours.
/// </para>
/// </summary>
public interface IPushDeliveryReceiptStore
{
    /// <summary>
    /// Marks the notification for <paramref name="messageId"/> in <paramref name="peerId"/> as delivered.
    /// Returns <c>true</c> when this is the first time the receipt is recorded (useful for de-duplication),
    /// or <c>false</c> when a receipt already existed within the reporting window.
    /// </summary>
    Task<bool> MarkDeliveredAsync(long peerId, int messageId);
    Task<bool> MarkDeliveredAsync(long recipientId, Peer peer, int messageId);
}

public sealed class PushDeliveryReceiptStore(IConnectionMultiplexer redis, ILogger<PushDeliveryReceiptStore> logger)
    : IPushDeliveryReceiptStore, ISingletonDependency
{
    private const string KeyPrefix = "push:delivered:";

    /// <summary>TTL of the delivery-receipt de-duplication window.</summary>
    private static readonly TimeSpan ReceiptTtl = TimeSpan.FromHours(24);

    public Task<bool> MarkDeliveredAsync(long peerId, int messageId) =>
        MarkAsync($"{KeyPrefix}{peerId}:{messageId}");

    public Task<bool> MarkDeliveredAsync(long recipientId, Peer peer, int messageId) =>
        MarkAsync($"{KeyPrefix}{recipientId}:{(int)peer.PeerType}:{peer.PeerId}:{messageId}");

    private async Task<bool> MarkAsync(RedisKey key)
    {
        try
        {
            return await redis.GetDatabase().StringSetAsync(key, "1", ReceiptTtl, When.NotExists);
        }
        catch (RedisException)
        {
            logger.LogWarning("Delivery receipt storage unavailable");
            throw;
        }
    }
}
