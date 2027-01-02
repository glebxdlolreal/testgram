using Microsoft.Extensions.Caching.Memory;

namespace MyTelegram.QueryHandlers.MongoDB.Messaging;

public sealed record FeedChannelSnapshot(IReadOnlyCollection<long> Channels);

public sealed class FeedChannelSnapshotCache : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions
    {
        SizeLimit = 2_000_000,
        CompactionPercentage = 0.2
    });

    public bool TryGet(string key, out FeedChannelSnapshot? snapshot) => _cache.TryGetValue(key, out snapshot);

    public void Set(string key, FeedChannelSnapshot snapshot, int channelCount, TimeSpan ttl) =>
        _cache.Set(key, snapshot, new MemoryCacheEntryOptions
        {
            Size = Math.Clamp(channelCount, 1, 10_000),
            AbsoluteExpirationRelativeToNow = ttl
        });

    public void Dispose() => _cache.Dispose();
}
