using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>
/// Correlates pending custom JSON webhook queries (<c>bots.answerWebhookJSONQuery</c>) by
/// <c>query_id</c> with TTL expiration and optional cross-process Redis pub/sub wakeups.
/// See https://corefork.telegram.org/method/bots.answerWebhookJSONQuery
/// </summary>
public interface IWebhookJsonQueryStore
{
    /// <summary>
    /// Allocates and registers a pending JSON query owned by <paramref name="botUserId"/>.
    /// </summary>
    Task<long> CreateQueryAsync(long botUserId, TimeSpan? ttl = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits up to <paramref name="timeout"/> for the bot to answer <paramref name="queryId"/>.
    /// Returns the JSON payload if answered in time, or <c>null</c> if the query expired or timed out.
    /// </summary>
    Task<string?> WaitForAnswerAsync(long queryId, TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records the bot's JSON answer for <paramref name="queryId"/>. Returns <c>false</c> when the query
    /// does not exist, belongs to a different bot, was already answered, or has expired.
    /// </summary>
    Task<bool> TryAnswerAsync(long botUserId, long queryId, string jsonData, CancellationToken cancellationToken = default);
}

public sealed class WebhookJsonQueryStore(
    IConnectionMultiplexer? redis = null,
    ILogger<WebhookJsonQueryStore>? logger = null) : IWebhookJsonQueryStore, ISingletonDependency
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(60);

    private const string PendingKeyPrefix = "bot:webhook_json_query:pending:";
    private const string AnswerKeyPrefix = "bot:webhook_json_query:answer:";
    private const string ChannelPrefix = "bot:webhook_json_query:ch:";

    private readonly ConcurrentDictionary<long, PendingEntry> _pending = new();

    private sealed record PendingEntry(
        long BotUserId,
        DateTimeOffset ExpiresAtUtc,
        TaskCompletionSource<string> Completion);

    public async Task<long> CreateQueryAsync(
        long botUserId,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default)
    {
        PruneExpired();

        var effectiveTtl = ttl.HasValue && ttl.Value > TimeSpan.Zero ? ttl.Value : DefaultTtl;
        var expiresAt = DateTimeOffset.UtcNow.Add(effectiveTtl);

        long queryId;
        PendingEntry entry;
        do
        {
            queryId = GeneratePositiveQueryId();
            entry = new PendingEntry(
                botUserId,
                expiresAt,
                new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        while (!_pending.TryAdd(queryId, entry));

        var db = GetRedisDatabase();
        if (db != null)
        {
            try
            {
                await db.StringSetAsync(
                    PendingKeyPrefix + queryId,
                    botUserId.ToString(),
                    effectiveTtl);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Failed to persist webhook JSON query {QueryId} to Redis; falling back to in-memory store", queryId);
            }
        }

        return queryId;
    }

    public async Task<string?> WaitForAnswerAsync(
        long queryId,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (queryId <= 0 || timeout <= TimeSpan.Zero)
        {
            return null;
        }

        var hasLocal = _pending.TryGetValue(queryId, out var entry);
        var effectiveTimeout = timeout;
        if (hasLocal && entry != null)
        {
            var remaining = entry.ExpiresAtUtc - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                _pending.TryRemove(queryId, out _);
                return null;
            }

            if (remaining < effectiveTimeout)
            {
                effectiveTimeout = remaining;
            }
        }

        var localTcs = entry?.Completion ?? new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Subscribe to Redis pub/sub so answers posted to another server process wake up this waiter too.
        ISubscriber? subscriber = null;
        RedisChannel? channel = null;
        Action<RedisChannel, RedisValue>? handler = null;

        var db = GetRedisDatabase();
        if (db != null)
        {
            try
            {
                var existing = await db.StringGetAsync(AnswerKeyPrefix + queryId);
                if (existing.HasValue)
                {
                    await db.KeyDeleteAsync(AnswerKeyPrefix + queryId);
                    _pending.TryRemove(queryId, out _);
                    localTcs.TrySetResult(existing.ToString());
                    return existing.ToString();
                }

                subscriber = redis!.GetSubscriber();
                channel = RedisChannel.Literal(ChannelPrefix + queryId);
                handler = (_, value) =>
                {
                    if (value.HasValue)
                    {
                        localTcs.TrySetResult(value.ToString());
                    }
                };
                await subscriber.SubscribeAsync(channel.Value, handler);

                // Re-check after subscribing to close the race window.
                var postSubscribe = await db.StringGetAsync(AnswerKeyPrefix + queryId);
                if (postSubscribe.HasValue)
                {
                    await db.KeyDeleteAsync(AnswerKeyPrefix + queryId);
                    _pending.TryRemove(queryId, out _);
                    localTcs.TrySetResult(postSubscribe.ToString());
                    return postSubscribe.ToString();
                }
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Redis subscription unavailable while waiting for webhook JSON query {QueryId}", queryId);
                subscriber = null;
            }
        }
        else if (!hasLocal)
        {
            return null;
        }

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts.CancelAfter(effectiveTimeout);

            var completedTask = await Task.WhenAny(
                localTcs.Task,
                Task.Delay(Timeout.InfiniteTimeSpan, linkedCts.Token));

            if (completedTask == localTcs.Task && localTcs.Task.IsCompletedSuccessfully)
            {
                return await localTcs.Task;
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _pending.TryRemove(queryId, out _);
            if (subscriber != null && channel.HasValue && handler != null)
            {
                try
                {
                    await subscriber.UnsubscribeAsync(channel.Value, handler);
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }
        }
    }

    public async Task<bool> TryAnswerAsync(
        long botUserId,
        long queryId,
        string jsonData,
        CancellationToken cancellationToken = default)
    {
        if (queryId <= 0 || botUserId <= 0)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;

        if (_pending.TryGetValue(queryId, out var entry))
        {
            if (entry.ExpiresAtUtc <= now)
            {
                _pending.TryRemove(queryId, out _);
                return false;
            }

            if (entry.BotUserId != botUserId)
            {
                return false;
            }

            if (!_pending.TryRemove(queryId, out _))
            {
                return false;
            }

            entry.Completion.TrySetResult(jsonData);

            var db = GetRedisDatabase();
            if (db != null)
            {
                try
                {
                    await db.KeyDeleteAsync(PendingKeyPrefix + queryId);
                    await db.StringSetAsync(AnswerKeyPrefix + queryId, jsonData, DefaultTtl);
                    await redis!.GetSubscriber().PublishAsync(RedisChannel.Literal(ChannelPrefix + queryId), jsonData);
                }
                catch (Exception ex)
                {
                    logger?.LogWarning(ex, "Failed to propagate webhook JSON query answer {QueryId} via Redis", queryId);
                }
            }

            return true;
        }

        // Cross-process path: query was created on another node and registered in Redis.
        var redisDb = GetRedisDatabase();
        if (redisDb == null)
        {
            return false;
        }

        try
        {
            var pendingKey = PendingKeyPrefix + queryId;
            var ownerValue = await redisDb.StringGetAsync(pendingKey);
            if (!ownerValue.HasValue || !long.TryParse(ownerValue.ToString(), out var ownerBotId) || ownerBotId != botUserId)
            {
                return false;
            }

            // Atomically claim the pending key so duplicate answers fail with QUERY_ID_INVALID.
            if (!await redisDb.KeyDeleteAsync(pendingKey))
            {
                return false;
            }

            await redisDb.StringSetAsync(AnswerKeyPrefix + queryId, jsonData, DefaultTtl);
            await redis!.GetSubscriber().PublishAsync(RedisChannel.Literal(ChannelPrefix + queryId), jsonData);
            return true;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Failed to answer webhook JSON query {QueryId} via Redis", queryId);
            return false;
        }
    }

    private IDatabase? GetRedisDatabase()
    {
        if (redis == null || !redis.IsConnected)
        {
            return null;
        }

        return redis.GetDatabase();
    }

    private void PruneExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, entry) in _pending)
        {
            if (entry.ExpiresAtUtc <= now)
            {
                _pending.TryRemove(key, out _);
            }
        }
    }

    private static long GeneratePositiveQueryId()
    {
        Span<byte> bytes = stackalloc byte[8];
        long value;
        do
        {
            RandomNumberGenerator.Fill(bytes);
            value = BitConverter.ToInt64(bytes) & long.MaxValue;
        }
        while (value <= 0);

        return value;
    }
}
