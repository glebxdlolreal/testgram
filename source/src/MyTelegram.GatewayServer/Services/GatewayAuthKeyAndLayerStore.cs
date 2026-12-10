using System.Text.Json;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.LayerTranscoding.MtProto;
using MyTelegram.LayerTranscoding.Schema;
using StackExchange.Redis;

namespace MyTelegram.GatewayServer.Services;

/// <summary>
/// Multi-tier (Memory + Redis + MongoDB) auth key and negotiated API layer store for GatewayServer.
/// Covers permanent keys, PFS temporary keys, and gateway restarts without losing active layers.
/// </summary>
public sealed class GatewayAuthKeyAndLayerStore(
    ITlLayerRegistry registry,
    IOptions<MyTelegramGatewayServerOption> options,
    ILogger<GatewayAuthKeyAndLayerStore> logger,
    IConnectionMultiplexer? redis = null,
    IMongoDatabase? readModelDatabase = null)
    : IAuthKeyStore, ISessionLayerStore
{
    private const string AuthKeyCollectionName = "eventflow-authkeyreadmodel";
    private const string DeviceCollectionName = "eventflow-devicereadmodel";
    private const string RedisAuthKeyPrefix = "gateway:ak:";
    private const string RedisLayerAkPrefix = "gateway:layer:ak:";
    private const string RedisLayerSidPrefix = "gateway:layer:sid:";
    private const long RecentAuthoritativeMissTtlMs = 5_000;
    private const long UnknownLayerMissTtlMs = 60_000;

    private readonly ConcurrentDictionary<long, byte[]> _authKeys = new();
    private readonly ConcurrentDictionary<(long AuthKeyId, long SessionId), int> _sessionLayers = new();
    private readonly ConcurrentDictionary<long, int> _authKeyLayers = new();
    private readonly ConcurrentDictionary<long, byte> _needsEgress = new();
    private readonly ConcurrentDictionary<long, byte> _knownCanonicalOnly = new();
    private readonly ConcurrentDictionary<(long AuthKeyId, long SessionId), byte> _mtProto1Sessions = new();
    private readonly ConcurrentDictionary<long, long> _recentMissMs = new();
    private readonly ConcurrentDictionary<long, long> _unknownLayerMissMs = new();
    private readonly int _canonicalLayer = registry.CanonicalLayer;
    private readonly TimeSpan _tempAuthKeyTtl = TimeSpan.FromMinutes(Math.Max(60, options.Value.TempAuthKeyExpirationMinutes));

    public async ValueTask<byte[]?> GetAuthKeyAsync(long authKeyId, CancellationToken cancellationToken = default)
    {
        var result = await ResolveAuthKeyAsync(authKeyId, cancellationToken).ConfigureAwait(false);
        return result.KeyData;
    }

    public async ValueTask<AuthKeyLookupResult> ResolveAuthKeyAsync(long authKeyId, CancellationToken cancellationToken = default)
    {
        if (authKeyId == 0)
        {
            return new AuthKeyLookupResult(null, IsAuthoritativeMiss: false);
        }

        if (_authKeys.TryGetValue(authKeyId, out var cached))
        {
            return new AuthKeyLookupResult(cached, IsAuthoritativeMiss: false);
        }

        if (_recentMissMs.TryGetValue(authKeyId, out var missedAt)
            && Environment.TickCount64 - missedAt < RecentAuthoritativeMissTtlMs)
        {
            return new AuthKeyLookupResult(null, IsAuthoritativeMiss: true);
        }

        // L2: Redis (gateway key cache + AuthServer's short-lived IDistributedCache entry)
        var (fromRedis, redisHealthy) = await TryLoadAuthKeyFromRedisAsync(authKeyId).ConfigureAwait(false);
        if (fromRedis is { Length: 256 })
        {
            _authKeys[authKeyId] = fromRedis;
            _recentMissMs.TryRemove(authKeyId, out _);
            return new AuthKeyLookupResult(fromRedis, IsAuthoritativeMiss: false);
        }

        // L3: MongoDB permanent auth key read model
        var (fromMongo, mongoHealthy) = await TryLoadAuthKeyFromMongoAsync(authKeyId, cancellationToken).ConfigureAwait(false);
        if (fromMongo is { Length: 256 })
        {
            _authKeys[authKeyId] = fromMongo;
            _recentMissMs.TryRemove(authKeyId, out _);
            _ = PersistAuthKeyToRedisSafeAsync(authKeyId, fromMongo, isPermanent: true);
            return new AuthKeyLookupResult(fromMongo, IsAuthoritativeMiss: false);
        }

        // Only treat a miss as authoritative when both Redis (if configured) and MongoDB are configured
        // and completed without errors. Before returning -404, allow a brief 25ms window in case a freshly
        // negotiated AuthKeyCreatedIntegrationEvent is still in flight via RabbitMQ.
        if (readModelDatabase != null && mongoHealthy && (redis == null || redisHealthy))
        {
            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
            if (_authKeys.TryGetValue(authKeyId, out var arrivedInMem))
            {
                return new AuthKeyLookupResult(arrivedInMem, IsAuthoritativeMiss: false);
            }

            var (retryRedis, retryHealthy) = await TryLoadAuthKeyFromRedisAsync(authKeyId).ConfigureAwait(false);
            if (retryRedis is { Length: 256 })
            {
                _authKeys[authKeyId] = retryRedis;
                _recentMissMs.TryRemove(authKeyId, out _);
                return new AuthKeyLookupResult(retryRedis, IsAuthoritativeMiss: false);
            }

            if (redis == null || retryHealthy)
            {
                _recentMissMs[authKeyId] = Environment.TickCount64;
                return new AuthKeyLookupResult(null, IsAuthoritativeMiss: true);
            }
        }

        return new AuthKeyLookupResult(null, IsAuthoritativeMiss: false);
    }

    public async ValueTask SetAuthKeyAsync(long authKeyId, byte[] authKeyData, bool isPermanent, CancellationToken cancellationToken = default)
    {
        if (authKeyId == 0 || authKeyData.Length != 256)
        {
            return;
        }

        _authKeys[authKeyId] = authKeyData;
        _recentMissMs.TryRemove(authKeyId, out _);
        await PersistAuthKeyToRedisSafeAsync(authKeyId, authKeyData, isPermanent).ConfigureAwait(false);
    }

    public async ValueTask<int?> GetLayerAsync(long authKeyId, long sessionId, CancellationToken cancellationToken = default)
    {
        if (authKeyId == 0)
        {
            return null;
        }

        if (sessionId != 0 && _sessionLayers.TryGetValue((authKeyId, sessionId), out var sidLayer))
        {
            return sidLayer;
        }

        if (_authKeyLayers.TryGetValue(authKeyId, out var akLayer))
        {
            return akLayer;
        }

        // Media temporary auth keys never send invokeWithLayer and have no DeviceReadModel row;
        // caching healthy misses avoids hitting Redis + MongoDB on every single media chunk.
        if (_unknownLayerMissMs.TryGetValue(authKeyId, out var missedAt)
            && Environment.TickCount64 - missedAt < UnknownLayerMissTtlMs)
        {
            return null;
        }

        // L2: Redis
        var (fromRedis, redisHealthy) = await TryLoadLayerFromRedisAsync(authKeyId, sessionId).ConfigureAwait(false);
        if (fromRedis.HasValue)
        {
            CacheLayerLocally(authKeyId, sessionId, fromRedis.Value);
            return fromRedis.Value;
        }

        // L3: MongoDB DeviceReadModel fallback for existing authorized sessions after a restart
        var (fromMongo, mongoHealthy) = await TryLoadLayerFromMongoAsync(authKeyId, cancellationToken).ConfigureAwait(false);
        if (fromMongo.HasValue && registry.IsValidLayer(fromMongo.Value))
        {
            CacheLayerLocally(authKeyId, sessionId, fromMongo.Value);
            return fromMongo.Value;
        }

        if ((redis == null || redisHealthy) && (readModelDatabase == null || mongoHealthy))
        {
            if (_unknownLayerMissMs.Count > 100_000)
            {
                _unknownLayerMissMs.Clear();
            }

            _unknownLayerMissMs[authKeyId] = Environment.TickCount64;
        }

        return null;
    }

    public async ValueTask SetLayerAsync(long authKeyId, long sessionId, int layer, bool isMtProto1 = false, CancellationToken cancellationToken = default)
    {
        if (authKeyId == 0)
        {
            return;
        }

        CacheLayerLocally(authKeyId, sessionId, layer, isMtProto1);
        await PersistLayerToRedisSafeAsync(authKeyId, sessionId, layer).ConfigureAwait(false);
    }

    public bool MayRequireEgressTranscoding(long authKeyId) => _needsEgress.ContainsKey(authKeyId);

    public async ValueTask<bool> MayRequireEgressTranscodingAsync(long authKeyId, CancellationToken cancellationToken = default)
    {
        if (authKeyId == 0)
        {
            return false;
        }

        if (_needsEgress.ContainsKey(authKeyId))
        {
            return true;
        }

        if (_knownCanonicalOnly.ContainsKey(authKeyId))
        {
            return false;
        }

        if (_unknownLayerMissMs.TryGetValue(authKeyId, out var missedAt)
            && Environment.TickCount64 - missedAt < UnknownLayerMissTtlMs)
        {
            return false;
        }

        // Cold-start lookup (runs when authKeyId layer is not yet cached locally so unsolicited pushes
        // on persistent push connections never bypass transcoding for non-canonical clients).
        var layer = await GetLayerAsync(authKeyId, 0, cancellationToken).ConfigureAwait(false);
        if (!layer.HasValue)
        {
            // Unknown cold-start temp key before invokeWithLayer arrives: do NOT permanently latch as canonical.
            return false;
        }

        if (layer.Value != _canonicalLayer)
        {
            _needsEgress[authKeyId] = 1;
            _knownCanonicalOnly.TryRemove(authKeyId, out _);
            return true;
        }

        _knownCanonicalOnly[authKeyId] = 1;
        return false;
    }

    public bool IsMtProto1Session(long authKeyId, long sessionId)
        => _mtProto1Sessions.ContainsKey((authKeyId, sessionId));

    public void MarkNeedsEgressInterception(long authKeyId)
    {
        if (authKeyId != 0)
        {
            _unknownLayerMissMs.TryRemove(authKeyId, out _);
            _knownCanonicalOnly.TryRemove(authKeyId, out _);
            _needsEgress[authKeyId] = 1;
        }
    }

    private void CacheLayerLocally(long authKeyId, long sessionId, int layer, bool isMtProto1 = false)
    {
        _unknownLayerMissMs.TryRemove(authKeyId, out _);
        // When an authKeyId switches layers (e.g. in-place APK upgrade L224 -> L237), evict stale
        // sibling session entries (such as reused Android push sessions) so they immediately inherit the new layer.
        if (_authKeyLayers.TryGetValue(authKeyId, out var prevLayer) && prevLayer != layer)
        {
            foreach (var key in _sessionLayers.Keys)
            {
                if (key.AuthKeyId == authKeyId)
                {
                    _sessionLayers.TryRemove(key, out _);
                }
            }
        }

        if (sessionId != 0)
        {
            _sessionLayers[(authKeyId, sessionId)] = layer;
            if (isMtProto1)
            {
                _mtProto1Sessions[(authKeyId, sessionId)] = 1;
            }
        }

        _authKeyLayers[authKeyId] = layer;
        if (layer != _canonicalLayer || isMtProto1)
        {
            _knownCanonicalOnly.TryRemove(authKeyId, out _);
            _needsEgress[authKeyId] = 1;
        }
        else if (!_needsEgress.ContainsKey(authKeyId))
        {
            _knownCanonicalOnly[authKeyId] = 1;
        }
    }

    private async Task<(byte[]? KeyData, bool Healthy)> TryLoadAuthKeyFromRedisAsync(long authKeyId)
    {
        if (redis == null)
        {
            return (null, false);
        }

        try
        {
            var db = redis.GetDatabase();
            var raw = await db.StringGetAsync(RedisAuthKeyPrefix + authKeyId.ToString("x")).ConfigureAwait(false);
            if (raw.HasValue)
            {
                var bytes = (byte[]?)raw;
                if (bytes is { Length: 256 })
                {
                    return (bytes, true);
                }
            }

            // Fallback: check AuthServer's IDistributedCache hash entry (`MyCacheKey.With("authkey", $"{authKeyId:x2}")`)
            var authServerKey = AuthKeyCacheItem.GetCacheKey(authKeyId);
            var distData = await db.HashGetAsync(authServerKey, "data").ConfigureAwait(false);
            if (distData.HasValue)
            {
                using var doc = JsonDocument.Parse((byte[])distData!);
                if (doc.RootElement.TryGetProperty("AuthKeyData", out var prop)
                    && prop.ValueKind == JsonValueKind.String)
                {
                    var keyBytes = prop.GetBytesFromBase64();
                    if (keyBytes.Length == 256)
                    {
                        var isPerm = doc.RootElement.TryGetProperty("IsPermanent", out var permProp)
                            && permProp.ValueKind == JsonValueKind.True;
                        _ = PersistAuthKeyToRedisSafeAsync(authKeyId, keyBytes, isPerm);
                        return (keyBytes, true);
                    }
                }
            }

            return (null, true);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Redis auth key lookup failed for authKeyId={AuthKeyId:x}", authKeyId);
            return (null, false);
        }
    }

    private async Task PersistAuthKeyToRedisSafeAsync(long authKeyId, byte[] authKeyData, bool isPermanent)
    {
        if (redis == null)
        {
            return;
        }

        try
        {
            var ttl = isPermanent ? TimeSpan.FromDays(7) : _tempAuthKeyTtl;
            await redis.GetDatabase()
                .StringSetAsync(RedisAuthKeyPrefix + authKeyId.ToString("x"), authKeyData, ttl)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Redis auth key persist failed for authKeyId={AuthKeyId:x}", authKeyId);
        }
    }

    private async Task<(byte[]? KeyData, bool Healthy)> TryLoadAuthKeyFromMongoAsync(long authKeyId, CancellationToken cancellationToken)
    {
        if (readModelDatabase == null)
        {
            return (null, false);
        }

        try
        {
            var doc = await readModelDatabase
                .GetCollection<BsonDocument>(AuthKeyCollectionName)
                .Find(Builders<BsonDocument>.Filter.Eq("AuthKeyId", authKeyId))
                .Project(Builders<BsonDocument>.Projection.Include("Data"))
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            if (doc == null || !doc.TryGetValue("Data", out var dataVal))
            {
                return (null, true);
            }

            var keyBytes = dataVal.BsonType switch
            {
                BsonType.Binary => dataVal.AsBsonBinaryData.Bytes,
                BsonType.Array => dataVal.AsBsonArray.Select(x => (byte)x.AsInt32).ToArray(),
                _ => null
            };
            return (keyBytes, true);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Mongo auth key lookup failed for authKeyId={AuthKeyId:x}", authKeyId);
            return (null, false);
        }
    }

    private async Task<(int? Layer, bool Healthy)> TryLoadLayerFromRedisAsync(long authKeyId, long sessionId)
    {
        if (redis == null)
        {
            return (null, false);
        }

        try
        {
            var db = redis.GetDatabase();
            // Prefer authoritative authKeyId-level layer first so in-place client layer upgrades
            // apply uniformly across reused push/download sessions.
            var akVal = await db.StringGetAsync($"{RedisLayerAkPrefix}{authKeyId:x}").ConfigureAwait(false);
            if (akVal.HasValue && int.TryParse(akVal.ToString(), out var l1))
            {
                return (l1, true);
            }

            if (sessionId != 0)
            {
                var sidVal = await db.StringGetAsync($"{RedisLayerSidPrefix}{authKeyId:x}:{sessionId:x}").ConfigureAwait(false);
                if (sidVal.HasValue && int.TryParse(sidVal.ToString(), out var l2))
                {
                    return (l2, true);
                }
            }

            return (null, true);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Redis layer lookup failed for authKeyId={AuthKeyId:x}", authKeyId);
            return (null, false);
        }
    }

    private async Task PersistLayerToRedisSafeAsync(long authKeyId, long sessionId, int layer)
    {
        if (redis == null)
        {
            return;
        }

        try
        {
            var db = redis.GetDatabase();
            var ttl = TimeSpan.FromDays(30);
            var layerStr = layer.ToString();
            await db.StringSetAsync($"{RedisLayerAkPrefix}{authKeyId:x}", layerStr, ttl).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Redis layer persist failed for authKeyId={AuthKeyId:x}", authKeyId);
        }
    }

    private async Task<(int? Layer, bool Healthy)> TryLoadLayerFromMongoAsync(long authKeyId, CancellationToken cancellationToken)
    {
        if (readModelDatabase == null)
        {
            return (null, false);
        }

        try
        {
            var filter = Builders<BsonDocument>.Filter.Or(
                Builders<BsonDocument>.Filter.Eq("PermAuthKeyId", authKeyId),
                Builders<BsonDocument>.Filter.Eq("TempAuthKeyId", authKeyId));

            var doc = await readModelDatabase
                .GetCollection<BsonDocument>(DeviceCollectionName)
                .Find(filter)
                .Project(Builders<BsonDocument>.Projection.Include("Layer"))
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            if (doc != null && doc.TryGetValue("Layer", out var lv))
            {
                var parsed = lv.BsonType switch
                {
                    BsonType.Int32 => lv.AsInt32,
                    BsonType.Int64 => (int)lv.AsInt64,
                    BsonType.Double => (int)lv.AsDouble,
                    _ => (int?)null
                };
                return (parsed, true);
            }

            return (null, true);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Mongo device layer lookup failed for authKeyId={AuthKeyId:x}", authKeyId);
            return (null, false);
        }
    }
}
