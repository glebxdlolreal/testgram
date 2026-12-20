using System.Diagnostics.Metrics;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Services.RpcFlood;

internal sealed class RedisRpcFloodLimiter(IConnectionMultiplexer redis, IOptions<RpcFloodOptions> options,
    ILogger<RedisRpcFloodLimiter> logger) : IRpcFloodLimiter
{
    private static readonly Meter Meter = new("MyTelegram.RpcFlood");
    private static readonly Counter<long> Failures = Meter.CreateCounter<long>("rpc.flood.redis_failures");
    private long _nextWarning;

    // Debt is measured in integer token-milliseconds: one request costs a full
    // period, and each elapsed millisecond repays capacity units of debt.
    private const string Script = """
        local time = redis.call('TIME')
        local now = time[1] * 1000 + math.floor(time[2] / 1000)
        local wait = 0
        local debts = {}
        for i, key in ipairs(KEYS) do
            local capacity = tonumber(ARGV[2*i-1])
            local period = tonumber(ARGV[2*i]) * 1000
            local state = redis.call('HMGET', key, 'at', 'debt')
            local elapsed = math.max(0, now - (tonumber(state[1]) or now))
            local debt = math.max(0, (tonumber(state[2]) or 0) - elapsed * capacity)
            debts[i] = debt + period
            local excess = debts[i] - period * capacity
            wait = math.max(wait, math.ceil(excess / (1000 * capacity)))
        end
        if wait > 0 then return wait end
        for i, key in ipairs(KEYS) do
            redis.call('HSET', key, 'at', now, 'debt', debts[i])
            redis.call('PEXPIRE', key, math.ceil(debts[i] / tonumber(ARGV[2*i-1])))
        end
        return 0
        """;

    public async Task CheckAsync(long userId, IObject request)
    {
        if (RpcFloodPolicy.Classify(userId, request) is not { } group)
            return;

        var limits = options.Value;
        var extra = group switch
        {
            RpcGroup.Send => limits.Send,
            RpcGroup.Edit => limits.Edit,
            RpcGroup.Search => limits.Search,
            _ => null
        };
        var prefix = $"rpc-flood:{{{userId}}}:";
        RedisKey[] keys = extra == null ? [prefix + "Global"] : [prefix + "Global", prefix + group];
        RedisValue[] args = extra == null
            ? [limits.Global.Capacity, limits.Global.PeriodSeconds]
            : [limits.Global.Capacity, limits.Global.PeriodSeconds, extra.Capacity, extra.PeriodSeconds];
        try
        {
            var wait = (int)await redis.GetDatabase().ScriptEvaluateAsync(Script, keys, args);
            if (wait > 0)
                RpcErrors.RpcErrors420.FloodWaitX.ThrowRpcError(wait);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            Failures.Add(1);
            var now = Environment.TickCount64;
            var next = Interlocked.Read(ref _nextWarning);
            if (now >= next && Interlocked.CompareExchange(ref _nextWarning, now + 60_000, next) == next)
                logger.LogWarning("Skipping RPC flood check due to Redis failure: {ErrorType}", ex.GetType().Name);
        }
    }
}
