using StackExchange.Redis;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

internal static class LoginAttemptLimit
{
    public static async Task CheckAsync(IConnectionMultiplexer redis, long id, string scope, int limit, int seconds)
    {
        const string script = """
            local count = redis.call('INCR', KEYS[1])
            if count == 1 then redis.call('EXPIRE', KEYS[1], ARGV[1]) end
            if count > tonumber(ARGV[2]) then return redis.call('TTL', KEYS[1]) end
            return 0
            """;
        var wait = (int)await redis.GetDatabase().ScriptEvaluateAsync(script,
            [new RedisKey($"ratelimit:auth:{scope}:{id}")], [seconds, limit]);
        if (wait != 0)
            RpcErrors.RpcErrors420.FloodWaitX.ThrowRpcError(Math.Max(1, wait));
    }
}
