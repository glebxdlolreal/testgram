using System.Buffers.Binary;
using System.Collections.Concurrent;
using StackExchange.Redis;

namespace MyTelegram.Services.Services;

/// <summary>
/// Redis-backed <see cref="IRpcAnswerStore"/> with automatic in-memory fallback when Redis is
/// unavailable or unconfigured (e.g. unit tests).
/// </summary>
public sealed class RpcAnswerStore : IRpcAnswerStore, ISingletonDependency
{
    private const string KeyPrefix = "mytelegram:rpc_ans:";
    private const int MaxStoredPayloadBytes = 1024 * 1024; // 1 MiB cap per cached RPC answer
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(15);
    private const string SaveIfNotDroppedLua =
        "local cur = redis.call('GET', KEYS[1]) " +
        "if cur and string.byte(cur, 1) == tonumber(ARGV[1]) then return 0 end " +
        "redis.call('SET', KEYS[1], ARGV[2], 'PX', tonumber(ARGV[3])) " +
        "return 1";

    private readonly IConnectionMultiplexer? _redis;
    private readonly ILogger<RpcAnswerStore> _logger;
    private readonly TimeSpan _ttl;
    private readonly ConcurrentDictionary<string, LocalEntry> _local = new();

    public RpcAnswerStore(ILogger<RpcAnswerStore> logger, IConnectionMultiplexer? redis = null)
        : this(logger, redis, DefaultTtl)
    {
    }

    internal RpcAnswerStore(ILogger<RpcAnswerStore> logger, IConnectionMultiplexer? redis, TimeSpan ttl)
    {
        _logger = logger;
        _redis = redis;
        _ttl = ttl;
    }

    public async Task MarkRunningAsync(long authKeyId, long reqMsgId)
    {
        if (reqMsgId == 0)
        {
            return;
        }

        var key = BuildKey(authKeyId, reqMsgId);
        var entry = new RpcAnswerEntry(RpcAnswerState.Running, reqMsgId, 0, null);
        SaveLocal(key, entry);

        if (_redis == null)
        {
            return;
        }

        try
        {
            var db = _redis.GetDatabase();
            // Fire-and-forget avoids adding a blocking Redis RTT ahead of every RPC execution while
            // still propagating Running state across CommandServer/QueryServer over the multiplexed pipeline.
            _ = db.StringSetAsync(key, Serialize(entry), _ttl, When.NotExists, CommandFlags.FireAndForget);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Redis MarkRunningAsync failed for reqMsgId={ReqMsgId}; using local fallback", reqMsgId);
        }

        await Task.CompletedTask;
    }

    public async Task<bool> SaveAnswerAsync(
        long authKeyId,
        long reqMsgId,
        long responseMsgId,
        int seqNo,
        ReadOnlyMemory<byte> serializedPayload)
    {
        if (reqMsgId == 0)
        {
            return true;
        }

        var key = BuildKey(authKeyId, reqMsgId);
        if (_local.TryGetValue(key, out var localExisting))
        {
            if (localExisting.ExpiresAtUtc > DateTime.UtcNow)
            {
                if (localExisting.Entry.State == RpcAnswerState.Dropped)
                {
                    return false;
                }
            }
            else
            {
                _local.TryRemove(key, out _);
            }
        }

        byte[]? payloadToStore = serializedPayload.Length <= MaxStoredPayloadBytes
            ? serializedPayload.ToArray()
            : null;
        var entry = new RpcAnswerEntry(
            RpcAnswerState.Completed,
            responseMsgId != 0 ? responseMsgId : reqMsgId,
            seqNo,
            payloadToStore);

        if (_redis != null)
        {
            try
            {
                var db = _redis.GetDatabase();
                var res = await db.ScriptEvaluateAsync(
                    SaveIfNotDroppedLua,
                    [(RedisKey)key],
                    [(int)RpcAnswerState.Dropped, (RedisValue)Serialize(entry), Math.Max(1L, (long)_ttl.TotalMilliseconds)]).ConfigureAwait(false);
                if (!res.IsNull && (int)res == 0)
                {
                    SaveLocal(key, new RpcAnswerEntry(RpcAnswerState.Dropped, entry.ResponseMsgId, seqNo, null));
                    return false;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Redis SaveAnswerAsync failed for reqMsgId={ReqMsgId}; using local fallback", reqMsgId);
            }
        }

        SaveLocal(key, entry);
        return true;
    }

    public async Task<RpcDropAnswerResult> TryDropAsync(long authKeyId, long reqMsgId)
    {
        if (reqMsgId == 0)
        {
            return new RpcDropAnswerResult(RpcAnswerState.Unknown, 0, 0, 0);
        }

        var key = BuildKey(authKeyId, reqMsgId);
        var current = await TryGetAsync(authKeyId, reqMsgId).ConfigureAwait(false);
        if (current == null || current.State == RpcAnswerState.Unknown || current.State == RpcAnswerState.Dropped)
        {
            return new RpcDropAnswerResult(RpcAnswerState.Unknown, 0, 0, 0);
        }

        var dropped = new RpcAnswerEntry(RpcAnswerState.Dropped, current.ResponseMsgId, current.SeqNo, null);
        SaveLocal(key, dropped);

        if (_redis != null)
        {
            try
            {
                var db = _redis.GetDatabase();
                await db.StringSetAsync(key, Serialize(dropped), _ttl).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Redis TryDropAsync failed for reqMsgId={ReqMsgId}", reqMsgId);
            }
        }

        return new RpcDropAnswerResult(
            current.State,
            current.ResponseMsgId != 0 ? current.ResponseMsgId : reqMsgId,
            current.SeqNo,
            current.PayloadBytes?.Length ?? 0);
    }

    public async Task<RpcAnswerEntry?> TryGetAsync(long authKeyId, long reqMsgId)
    {
        if (reqMsgId == 0)
        {
            return null;
        }

        var key = BuildKey(authKeyId, reqMsgId);
        if (_redis != null)
        {
            try
            {
                var db = _redis.GetDatabase();
                var raw = await db.StringGetAsync(key).ConfigureAwait(false);
                if (raw.HasValue)
                {
                    var bytes = (byte[]?)raw;
                    if (bytes != null)
                    {
                        return Deserialize(bytes);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Redis TryGetAsync failed for reqMsgId={ReqMsgId}; checking local fallback", reqMsgId);
            }
        }

        if (_local.TryGetValue(key, out var local))
        {
            if (local.ExpiresAtUtc > DateTime.UtcNow)
            {
                return local.Entry;
            }

            _local.TryRemove(key, out _);
        }

        return null;
    }

    public async Task<RpcAnswerState> GetStateAsync(long authKeyId, long reqMsgId)
    {
        var entry = await TryGetAsync(authKeyId, reqMsgId).ConfigureAwait(false);
        return entry?.State ?? RpcAnswerState.Unknown;
    }

    private void SaveLocal(string key, RpcAnswerEntry entry)
    {
        var now = DateTime.UtcNow;
        _local[key] = new LocalEntry(entry, now + _ttl);
        if (_local.Count > 20_000)
        {
            foreach (var kv in _local)
            {
                if (kv.Value.ExpiresAtUtc <= now)
                {
                    _local.TryRemove(kv.Key, out _);
                }
            }
        }
    }

    private static string BuildKey(long authKeyId, long reqMsgId) => $"{KeyPrefix}{authKeyId:x}:{reqMsgId:x}";

    // Compact binary format: [state:1][responseMsgId:8][seqNo:4][payloadLen:4][payload:N]
    private static byte[] Serialize(RpcAnswerEntry entry)
    {
        var payloadLen = entry.PayloadBytes?.Length ?? 0;
        var buf = new byte[1 + 8 + 4 + 4 + payloadLen];
        buf[0] = (byte)entry.State;
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(1, 8), entry.ResponseMsgId);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(9, 4), entry.SeqNo);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(13, 4), payloadLen);
        if (payloadLen > 0)
        {
            entry.PayloadBytes!.CopyTo(buf.AsSpan(17));
        }

        return buf;
    }

    private static RpcAnswerEntry? Deserialize(byte[] buf)
    {
        if (buf.Length < 17)
        {
            return null;
        }

        var state = (RpcAnswerState)buf[0];
        var responseMsgId = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(1, 8));
        var seqNo = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(9, 4));
        var payloadLen = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(13, 4));
        byte[]? payload = null;
        if (payloadLen > 0 && buf.Length >= 17 + payloadLen)
        {
            payload = buf.AsSpan(17, payloadLen).ToArray();
        }

        return new RpcAnswerEntry(state, responseMsgId, seqNo, payload);
    }

    private sealed record LocalEntry(RpcAnswerEntry Entry, DateTime ExpiresAtUtc);
}
