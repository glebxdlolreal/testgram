using System.Collections.Concurrent;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Interfaces;

namespace MyTelegram.Messenger.Services.Boosts;

/// <summary>
/// In-process snapshot of each channel/supergroup's current boost level so synchronous
/// <c>ChatConverterService.ToChannelCore</c> calls never hit MongoDB per channel while still
/// reflecting real boosts even before a channel emits its first <c>ChannelBoostLevelUpdatedEvent</c>.
/// Mirrors <see cref="MyTelegram.Messenger.Services.Bots.IBotVerificationCache"/>.
/// </summary>
public interface IChannelBoostLevelCache
{
    /// <summary>Cached boost level for <paramref name="channelId"/>, or <c>0</c> if unboosted.</summary>
    int GetLevel(long channelId);

    /// <summary>
    /// Returns the authoritative cached level (including <c>0</c>) once the cache has loaded or an
    /// explicit update was recorded for <paramref name="channelId"/>; returns <c>null</c> only
    /// before initial load when no explicit value is known.
    /// </summary>
    int? TryGetLevel(long channelId);

    /// <summary>Reloads active channel boost levels when the snapshot is older than <see cref="RefreshInterval"/>.</summary>
    Task EnsureFreshAsync(CancellationToken cancellationToken = default);

    /// <summary>Immediately records a freshly computed level for <paramref name="channelId"/>.</summary>
    void SetLevel(long channelId, int level);

    /// <summary>Drops cached entry for <paramref name="channelId"/> and forces refresh on next check.</summary>
    void Invalidate(long channelId);
}

public sealed class ChannelBoostLevelCache(
    IMongoDatabase mongoDatabase,
    IBoostLevelCalculator boostLevelCalculator,
    ILogger<ChannelBoostLevelCache> logger) : IChannelBoostLevelCache, ISingletonDependency
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<long, int> _levels = new();
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private DateTime _loadedAt = DateTime.MinValue;

    public int GetLevel(long channelId)
    {
        return channelId != 0 && _levels.TryGetValue(channelId, out var level) ? level : 0;
    }

    public int? TryGetLevel(long channelId)
    {
        if (channelId == 0)
        {
            return 0;
        }

        if (_levels.TryGetValue(channelId, out var level))
        {
            return level;
        }

        return _loadedAt != DateTime.MinValue ? 0 : null;
    }

    public void SetLevel(long channelId, int level)
    {
        if (channelId == 0)
        {
            return;
        }

        if (level <= 0 && _loadedAt != DateTime.MinValue)
        {
            _levels.TryRemove(channelId, out _);
        }
        else
        {
            _levels[channelId] = Math.Max(0, level);
        }
    }

    public void Invalidate(long channelId)
    {
        if (channelId != 0)
        {
            _levels.TryRemove(channelId, out _);
        }

        _loadedAt = DateTime.MinValue;
    }

    public async Task EnsureFreshAsync(CancellationToken cancellationToken = default)
    {
        if (DateTime.UtcNow - _loadedAt < RefreshInterval)
        {
            return;
        }

        if (!await _refreshLock.WaitAsync(0, cancellationToken))
        {
            return;
        }

        try
        {
            if (DateTime.UtcNow - _loadedAt < RefreshInterval)
            {
                return;
            }

            var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var docs = await mongoDatabase.GetCollection<BsonDocument>(BoostSlotHelper.CollectionName)
                .Find(Builders<BsonDocument>.Filter.Gt("ChannelId", 0L))
                .ToListAsync(cancellationToken);

            var totalsByChannel = new Dictionary<long, int>();
            foreach (var doc in docs)
            {
                var parsed = BoostDocumentReader.Parse(doc);
                if (parsed.ChannelId <= 0 || !parsed.IsActive(now))
                {
                    continue;
                }

                totalsByChannel[parsed.ChannelId] =
                    totalsByChannel.GetValueOrDefault(parsed.ChannelId) + parsed.Multiplier;
            }

            var channelIds = totalsByChannel.Keys.ToList();
            var channelMeta = new Dictionary<long, (int ParticipantsCount, bool IsMegaGroup)>();
            if (channelIds.Count > 0)
            {
                var channelDocs = await mongoDatabase.GetCollection<BsonDocument>("eventflow-channelreadmodel")
                    .Find(Builders<BsonDocument>.Filter.In("ChannelId", channelIds))
                    .Project(Builders<BsonDocument>.Projection
                        .Include("ChannelId")
                        .Include("ParticipantsCount")
                        .Include("Broadcast"))
                    .ToListAsync(cancellationToken);

                foreach (var chDoc in channelDocs)
                {
                    var chId = BoostDocumentReader.GetInt64(chDoc, "ChannelId");
                    var participants = BoostDocumentReader.GetInt32(chDoc, "ParticipantsCount");
                    var broadcast = BoostDocumentReader.GetBool(chDoc, "Broadcast");
                    channelMeta[chId] = (participants, !broadcast);
                }
            }

            var seen = new HashSet<long>();
            foreach (var (chId, totalBoosts) in totalsByChannel)
            {
                channelMeta.TryGetValue(chId, out var meta);
                var level = boostLevelCalculator.CalculateLevel(totalBoosts, meta.ParticipantsCount, meta.IsMegaGroup);
                if (level > 0)
                {
                    _levels[chId] = level;
                    seen.Add(chId);
                }
            }

            foreach (var chId in _levels.Keys.Where(id => !seen.Contains(id)))
            {
                _levels.TryRemove(chId, out _);
            }

            _loadedAt = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to refresh channel boost level cache");
        }
        finally
        {
            _refreshLock.Release();
        }
    }
}
