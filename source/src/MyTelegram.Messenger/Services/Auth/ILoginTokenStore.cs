using System.Text.Json;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Services.Auth;

public sealed record LoginTokenCacheItem(
    long AuthKeyId,
    long UserId,
    byte[] Token,
    int ExpireDate,
    int DcId,
    long SourcePermAuthKeyId = 0);

/// <summary>
/// Shared Redis-backed store for accepted QR-code login tokens (<c>auth.exportLoginToken</c>,
/// <c>auth.acceptLoginToken</c>, <c>auth.importLoginToken</c>), replacing process-local caches.
/// </summary>
public interface ILoginTokenStore
{
    Task StoreAcceptedTokenAsync(LoginTokenCacheItem item, TimeSpan ttl, CancellationToken cancellationToken = default);
    Task<LoginTokenCacheItem?> ConsumeByAuthKeyIdAsync(long authKeyId, CancellationToken cancellationToken = default);
    Task<LoginTokenCacheItem?> ConsumeByTokenAsync(ReadOnlyMemory<byte> token, CancellationToken cancellationToken = default);
}

public sealed class RedisLoginTokenStore(IConnectionMultiplexer redis) : ILoginTokenStore, ISingletonDependency
{
    public async Task StoreAcceptedTokenAsync(LoginTokenCacheItem item, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        var db = redis.GetDatabase();
        var effectiveTtl = ttl > TimeSpan.Zero ? ttl : TimeSpan.FromSeconds(60);
        var payload = System.Text.Json.JsonSerializer.Serialize(item);

        var authKeyRedisKey = GetAuthKeyRedisKey(item.AuthKeyId);
        var tokenRedisKey = GetTokenRedisKey(item.Token);

        await Task.WhenAll(
            db.StringSetAsync(authKeyRedisKey, payload, effectiveTtl),
            db.StringSetAsync(tokenRedisKey, payload, effectiveTtl));
    }

    public async Task<LoginTokenCacheItem?> ConsumeByAuthKeyIdAsync(long authKeyId, CancellationToken cancellationToken = default)
    {
        var db = redis.GetDatabase();
        var value = await db.StringGetDeleteAsync(GetAuthKeyRedisKey(authKeyId));
        if (!value.HasValue)
        {
            return null;
        }

        LoginTokenCacheItem? item;
        try
        {
            item = System.Text.Json.JsonSerializer.Deserialize<LoginTokenCacheItem>(value.ToString());
        }
        catch
        {
            return null;
        }

        if (item != null && item.Token.Length > 0)
        {
            await db.KeyDeleteAsync(GetTokenRedisKey(item.Token));
        }

        return item;
    }

    public async Task<LoginTokenCacheItem?> ConsumeByTokenAsync(ReadOnlyMemory<byte> token, CancellationToken cancellationToken = default)
    {
        if (token.Length == 0)
        {
            return null;
        }

        var db = redis.GetDatabase();
        var value = await db.StringGetDeleteAsync(GetTokenRedisKey(token.Span));
        if (!value.HasValue)
        {
            return null;
        }

        LoginTokenCacheItem? item;
        try
        {
            item = System.Text.Json.JsonSerializer.Deserialize<LoginTokenCacheItem>(value.ToString());
        }
        catch
        {
            return null;
        }

        if (item != null)
        {
            await db.KeyDeleteAsync(GetAuthKeyRedisKey(item.AuthKeyId));
        }

        return item;
    }

    internal static string GetAuthKeyRedisKey(long authKeyId) => $"auth:qrlogin:authkey:{authKeyId}";
    internal static string GetTokenRedisKey(ReadOnlySpan<byte> token) => $"auth:qrlogin:token:{Convert.ToHexString(token)}";
}
