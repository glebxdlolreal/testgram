using StackExchange.Redis;

namespace MyTelegram.GatewayServer.Services;

// The native server owns the MTProto session, sequence numbers and encryption. Share only
// the transport address of the dedicated socket, expiring at its disconnect deadline.
public sealed class PushConnectionStore(ILogger<PushConnectionStore> logger, IConnectionMultiplexer? redis = null)
{
    private readonly ConcurrentDictionary<string, string> _routes = new();

    public async Task TrackAsync(string connection, long authKey, long session)
    {
        if (redis == null || session == 0 || authKey == 0) return;
        var key = InternalPushRoute.Key(authKey, session);
        _routes[connection] = key;
        try
        {
            await redis.GetDatabase().StringSetAsync(key, connection, TimeSpan.FromSeconds(420));
        }
        catch (RedisException) { logger.LogWarning("Could not register internal push connection"); }
    }

    public async Task DisconnectAsync(string connection)
    {
        if (redis == null || !_routes.TryRemove(connection, out var key)) return;
        try
        {
            // A reconnect may already have replaced this route.
            var tx = redis.GetDatabase().CreateTransaction();
            tx.AddCondition(Condition.StringEqual(key, connection));
            var delete = tx.KeyDeleteAsync(key);
            if (await tx.ExecuteAsync()) await delete;
        }
        catch (RedisException) { logger.LogWarning("Could not expire internal push connection"); }
    }
}
