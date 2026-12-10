using System.Collections.Concurrent;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Services.Phone;

public interface IUserAccessHashKeyCache
{
    Task RememberAsync(long userId, long accessHashKeyId);
    Task<long?> GetAsync(long userId);
}

public sealed class UserAccessHashKeyCache(IConnectionMultiplexer redis) : IUserAccessHashKeyCache, ISingletonDependency
{
    private const long RefreshIntervalMs = 60L * 60 * 1000; // Refresh Redis TTL at most once per hour for unchanged key
    private readonly ConcurrentDictionary<long, (long AccessHashKeyId, long NextRefreshTicks)> _knownKeys = new();

    private static RedisKey GetKey(long userId) => $"mytelegram:user-access-hash-key:{userId}";

    public Task RememberAsync(long userId, long accessHashKeyId)
    {
        if (userId == 0 || accessHashKeyId == 0)
        {
            return Task.CompletedTask;
        }

        var now = Environment.TickCount64;
        if (_knownKeys.TryGetValue(userId, out var existing) &&
            existing.AccessHashKeyId == accessHashKeyId &&
            now < existing.NextRefreshTicks)
        {
            return Task.CompletedTask;
        }

        _knownKeys[userId] = (accessHashKeyId, now + RefreshIntervalMs);
        if (_knownKeys.Count > 100_000)
        {
            _knownKeys.Clear();
        }

        _ = redis.GetDatabase().StringSetAsync(
            GetKey(userId),
            accessHashKeyId,
            TimeSpan.FromDays(30),
            flags: CommandFlags.FireAndForget);
        return Task.CompletedTask;
    }

    public async Task<long?> GetAsync(long userId)
    {
        if (userId == 0)
        {
            return null;
        }

        if (_knownKeys.TryGetValue(userId, out var cached) && cached.AccessHashKeyId != 0)
        {
            return cached.AccessHashKeyId;
        }

        var value = await redis.GetDatabase().StringGetAsync(GetKey(userId));
        if (!value.HasValue || !long.TryParse(value.ToString(), out var accessHashKeyId) || accessHashKeyId == 0)
        {
            return null;
        }

        _knownKeys[userId] = (accessHashKeyId, Environment.TickCount64 + RefreshIntervalMs);
        return accessHashKeyId;
    }
}
