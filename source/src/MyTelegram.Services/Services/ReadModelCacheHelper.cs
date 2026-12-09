using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;

namespace MyTelegram.Services.Services;

public class ReadModelCacheHelper<TReadModel> : IReadModelCacheHelper<TReadModel>
{
    private const long DefaultSizeLimit = 100_000;
    private static readonly TimeSpan DefaultSlidingExpiration = TimeSpan.FromHours(1);

    private static readonly MemoryCache SharedCache = new(new MemoryCacheOptions
    {
        SizeLimit = DefaultSizeLimit,
        CompactionPercentage = 0.2
    });

    private static readonly ConcurrentDictionary<string, HashSet<long>> SharedReadModelIds = new(StringComparer.Ordinal);
    private static readonly object SharedSyncLock = new();

    private readonly MemoryCache _cache;
    private readonly ConcurrentDictionary<string, HashSet<long>> _readModelIds;
    private readonly object _syncLock;
    private readonly TimeSpan _slidingExpiration;

    public ReadModelCacheHelper()
        : this(SharedCache, SharedReadModelIds, SharedSyncLock, DefaultSlidingExpiration)
    {
    }

    public ReadModelCacheHelper(long sizeLimit, TimeSpan? slidingExpiration = null)
        : this(
            new MemoryCache(new MemoryCacheOptions
            {
                SizeLimit = Math.Max(sizeLimit, 1),
                CompactionPercentage = 0.2
            }),
            new ConcurrentDictionary<string, HashSet<long>>(StringComparer.Ordinal),
            new object(),
            slidingExpiration ?? DefaultSlidingExpiration)
    {
    }

    private ReadModelCacheHelper(
        MemoryCache cache,
        ConcurrentDictionary<string, HashSet<long>> readModelIds,
        object syncLock,
        TimeSpan slidingExpiration)
    {
        _cache = cache;
        _readModelIds = readModelIds;
        _syncLock = syncLock;
        _slidingExpiration = slidingExpiration;
    }

    public async Task<TReadModel?> GetOrCreateAsync(long readModelId, Func<Task<TReadModel?>> createFactory, Func<TReadModel, string> createReadModelIdFunc)
    {
        if (_cache.TryGetValue(readModelId, out TReadModel? readModel))
        {
            return readModel;
        }

        readModel = await createFactory().ConfigureAwait(false);
        if (readModel == null)
        {
            return readModel;
        }

        var id = createReadModelIdFunc(readModel);
        lock (_syncLock)
        {
            if (_cache.TryGetValue(readModelId, out TReadModel? existing))
            {
                return existing;
            }

            AddCore(readModelId, id, readModel);
        }

        return readModel;
    }

    public bool TryGetReadModel(long readModelId, out TReadModel? readModel)
    {
        return _cache.TryGetValue(readModelId, out readModel);
    }

    public bool TryGetReadModel(string readModelId, out TReadModel? readModel)
    {
        lock (_syncLock)
        {
            if (_readModelIds.TryGetValue(readModelId, out var keys))
            {
                foreach (var key in keys)
                {
                    if (_cache.TryGetValue(key, out readModel))
                    {
                        return true;
                    }
                }
            }
        }

        readModel = default;
        return false;
    }

    public void Add(long id, string readModelId, TReadModel readModel)
    {
        lock (_syncLock)
        {
            AddCore(id, readModelId, readModel);
        }
    }

    public void Remove(string readModelId)
    {
        lock (_syncLock)
        {
            if (_readModelIds.TryRemove(readModelId, out var keys))
            {
                foreach (var key in keys)
                {
                    _cache.Remove(key);
                }
            }
        }
    }

    public void RemoveById(long id)
    {
        lock (_syncLock)
        {
            _cache.Remove(id);
        }
    }

    public TReadModel? Get(string readModelId)
    {
        return TryGetReadModel(readModelId, out var readModel) ? readModel : default;
    }

    public void Compact(double percentage)
    {
        _cache.Compact(percentage);
    }

    private void AddCore(long id, string readModelId, TReadModel readModel)
    {
        var entryOptions = new MemoryCacheEntryOptions
        {
            Size = 1,
            SlidingExpiration = _slidingExpiration
        };
        entryOptions.RegisterPostEvictionCallback((evictedKey, _, reason, _) =>
        {
            if (reason == EvictionReason.Replaced || evictedKey is not long typedKey)
            {
                return;
            }

            lock (_syncLock)
            {
                // Skip removing the index entry if the key was re-added before this async callback ran
                if (_cache.TryGetValue(typedKey, out _))
                {
                    return;
                }

                if (_readModelIds.TryGetValue(readModelId, out var existingKeys))
                {
                    existingKeys.Remove(typedKey);
                    if (existingKeys.Count == 0)
                    {
                        _readModelIds.TryRemove(readModelId, out _);
                    }
                }
            }
        });

        _cache.Set(id, readModel, entryOptions);
        if (!_readModelIds.TryGetValue(readModelId, out var keys))
        {
            keys = [];
            _readModelIds[readModelId] = keys;
        }

        keys.Add(id);
    }
}