using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Services.Auth;

public sealed record WebTokenAuthRecord(long UserId, int ApiId, long ExpiresAtUnix);

/// <summary>
/// Shared Redis-backed single-use store for <c>auth.importWebTokenAuthorization</c> tokens.
/// </summary>
public interface IWebTokenAuthStore
{
    Task StoreAsync(string token, WebTokenAuthRecord record, TimeSpan ttl, CancellationToken cancellationToken = default);
    Task<bool> CancelAsync(string token, long userId);
    Task<WebTokenAuthRecord?> ConsumeAsync(string token, CancellationToken cancellationToken = default);
}

public sealed class RedisWebTokenAuthStore(IConnectionMultiplexer redis) : IWebTokenAuthStore, ISingletonDependency
{
    public async Task StoreAsync(string token, WebTokenAuthRecord record, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new ArgumentException("Token must not be empty.", nameof(token));
        }

        var db = redis.GetDatabase();
        var json = System.Text.Json.JsonSerializer.Serialize(record);
        await db.StringSetAsync(GetKey(token), json, ttl > TimeSpan.Zero ? ttl : TimeSpan.FromMinutes(5));
    }

    public async Task<bool> CancelAsync(string token, long userId)
    {
        if (userId <= 0 || string.IsNullOrWhiteSpace(token)) return false;
        var db = redis.GetDatabase();
        var key = GetKey(token);
        var value = await db.StringGetAsync(key);
        if (value.IsNullOrEmpty) return false;
        WebTokenAuthRecord? item;
        try
        {
            item = System.Text.Json.JsonSerializer.Deserialize<WebTokenAuthRecord>(value.ToString());
        }
        catch (JsonException)
        {
            return false;
        }
        if (item == null || item.UserId != userId) return false;
        if (item.ExpiresAtUnix > 0 && item.ExpiresAtUnix <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            RpcErrors.RpcErrors400.AuthTokenExpired.ThrowRpcError();

        // Competes with import's GETDEL without consuming a different user's token.
        var transaction = db.CreateTransaction();
        transaction.AddCondition(Condition.StringEqual(key, value));
        var remove = transaction.KeyDeleteAsync(key);
        return await transaction.ExecuteAsync() && await remove;
    }

    public async Task<WebTokenAuthRecord?> ConsumeAsync(string token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var db = redis.GetDatabase();
        var value = await db.StringGetDeleteAsync(GetKey(token));
        if (!value.HasValue)
        {
            return null;
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<WebTokenAuthRecord>(value.ToString());
        }
        catch
        {
            return null;
        }
    }

    internal static string GetKey(string token)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        return $"auth:webtoken:{hash}";
    }
}
