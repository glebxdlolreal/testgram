using GetPtsByPermAuthKeyIdQuery = MyTelegram.Queries.GetPtsByPermAuthKeyIdQuery;

namespace MyTelegram.Messenger.Services.Caching;

public class PtsHelper(IQueryProcessor queryProcessor) : IPtsHelper, ISingletonDependency
{
    private readonly ConcurrentDictionary<long, PtsCacheItem> _ownerToPtsDict = new();
    private readonly ConcurrentDictionary<long, PtsCacheItem> _permAuthKeyIdToPtsDict = new();

    public int GetCachedPts(long ownerId)
    {
        if (_ownerToPtsDict.TryGetValue(ownerId, out var cacheItem))
        {
            return cacheItem.Pts;
        }

        return MyTelegramConsts.PtsInitId;
    }

    public async Task<PtsCacheItem> GetPtsForUserAsync(long userId)
    {
        if (!_ownerToPtsDict.TryGetValue(userId, out var ptsCacheItem))
        {
            var ptsReadModel = await queryProcessor.ProcessAsync(new GetPtsByPeerIdQuery(userId));
            if (ptsReadModel != null)
            {
                ptsCacheItem = new PtsCacheItem(
                    ptsReadModel.PeerId,
                    Math.Max(ptsReadModel.Pts, MyTelegramConsts.PtsInitId),
                    ptsReadModel.Qts,
                    ptsReadModel.Date,
                    ptsReadModel.Seq,
                    ptsReadModel.UnreadCount);
            }
            else
            {
                ptsCacheItem = new PtsCacheItem(userId, date: DateTime.UtcNow.ToTimestamp());
            }

            ptsCacheItem = _ownerToPtsDict.GetOrAdd(userId, ptsCacheItem);
        }

        return ptsCacheItem;
    }

    public async Task<PtsCacheItem> GetPtsForAuthKeyIdAsync(long userId, long permAuthKeyId)
    {
        if (!_permAuthKeyIdToPtsDict.TryGetValue(permAuthKeyId, out var ptsCacheItem))
        {
            var ptsForAuthKeyIdReadModel =
                await queryProcessor.ProcessAsync(new GetPtsByPermAuthKeyIdQuery(userId, permAuthKeyId));
            if (ptsForAuthKeyIdReadModel != null)
            {
                ptsCacheItem = new PtsCacheItem(ptsForAuthKeyIdReadModel.PeerId, ptsForAuthKeyIdReadModel.Pts,
                    ptsForAuthKeyIdReadModel.Qts);
            }
            else
            {
                ptsCacheItem = new PtsCacheItem(userId);
            }
            _permAuthKeyIdToPtsDict.TryAdd(permAuthKeyId, ptsCacheItem);
        }

        return ptsCacheItem;
    }

    public async Task<bool> UpdatePtsForAuthKeyIdAsync(long userId, long permAuthKeyId, int pts, bool forceUpdate)
    {
        if (!_permAuthKeyIdToPtsDict.TryGetValue(permAuthKeyId, out var ptsCacheItem))
        {
            var ptsForAuthKeyIdReadModel =
                await queryProcessor.ProcessAsync(new GetPtsByPermAuthKeyIdQuery(userId, permAuthKeyId));
            if (ptsForAuthKeyIdReadModel != null)
            {
                ptsCacheItem = new PtsCacheItem(ptsForAuthKeyIdReadModel.PeerId, ptsForAuthKeyIdReadModel.Pts,
                    ptsForAuthKeyIdReadModel.Qts);
            }
            else
            {
                ptsCacheItem = new PtsCacheItem(userId);
            }

            _permAuthKeyIdToPtsDict.TryAdd(permAuthKeyId, ptsCacheItem);
        }

        if (ptsCacheItem.Pts + 1 == pts || forceUpdate)
        {
            var ptsCount = pts - ptsCacheItem.Pts;
            if (ptsCount > 0)
            {
                ptsCacheItem.AddPts(ptsCount);
                return true;
            }
        }
        else
        {
            // Console.WriteLine($"Current pts is:{ptsCacheItem.Pts} newPts:{pts}");
        }

        return false;
    }

    public async Task<int> IncrementPtsAsync(long ownerId, int currentPts, int ptsCount = 1, long permAuthKeyId = 0, int newUnreadCount = 0)
    {
        if (!_ownerToPtsDict.TryGetValue(ownerId, out var cacheItem))
        {
            cacheItem = await GetPtsForUserAsync(ownerId).ConfigureAwait(false);
        }

        if (currentPts > 0)
        {
            // Monotonic watermark update: never over-increment past the authoritative allocated PTS
            // on duplicate deliveries or out-of-order replays.
            cacheItem.TryAdvancePts(currentPts);
        }
        else if (ptsCount > 0)
        {
            cacheItem.AddPts(ptsCount);
        }

        if (newUnreadCount != 0)
        {
            cacheItem.AddUnreadCount(newUnreadCount);
        }

        return cacheItem.Pts;
    }

    public async Task<int> IncrementQtsAsync(long ownerId, int currentQts, int qtsCount = 1, long permAuthKeyId = 0)
    {
        if (!_ownerToPtsDict.TryGetValue(ownerId, out var cacheItem))
        {
            cacheItem = await GetPtsForUserAsync(ownerId).ConfigureAwait(false);
        }

        if (currentQts > 0)
        {
            cacheItem.TryAdvanceQts(currentQts);
        }
        else if (qtsCount > 0)
        {
            cacheItem.AddQts(qtsCount);
        }

        return cacheItem.Qts;
    }

    public Task SyncCachedPtsToReadModelAsync(long ownerId)
    {
        if (_ownerToPtsDict.TryGetValue(ownerId, out _))
        {
            //var command = new UpdatePtsCommand(PtsId.Create(ownerId), ownerId, cacheItem.Pts);
            //await _commandBus.PublishAsync(command, CancellationToken.None);
        }

        return Task.CompletedTask;
    }
}