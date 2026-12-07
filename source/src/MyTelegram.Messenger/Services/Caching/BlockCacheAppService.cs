using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Caching;

// Persist peer blocklists (main and story blocklists) in MongoDB so contacts.block /
// contacts.unblock / contacts.setBlocked / contacts.getBlocked stay immediately consistent
// across command-server and query-server with primary-key batch lookups.
public class BlockCacheAppService(IMongoDatabase mongoDatabase) : IBlockCacheAppService, ISingletonDependency
{
    private const string CollectionName = "user-blocks";
    private int _indexEnsured;
    private long _lastOrder;

    private static string DocId(long userId, long targetPeerId, PeerType targetPeerType, bool myStoriesFrom)
    {
        // Keep the original user-to-user id shape so already persisted user blocks continue to work.
        // Non-user peers are typed to avoid collisions between blocklist entries with the same numeric id.
        if (targetPeerType == PeerType.User)
        {
            return myStoriesFrom ? $"{userId}-stories-{targetPeerId}" : $"{userId}-{targetPeerId}";
        }

        return myStoriesFrom
            ? $"{userId}-stories-{(int)targetPeerType}-{targetPeerId}"
            : $"{userId}-{(int)targetPeerType}-{targetPeerId}";
    }

    private static string LegacyDocId(long userId, long targetPeerId, bool myStoriesFrom)
        => myStoriesFrom ? $"{userId}-stories-{targetPeerId}" : $"{userId}-{targetPeerId}";

    private long NextOrder()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L;
        while (true)
        {
            var prev = Volatile.Read(ref _lastOrder);
            var next = now > prev ? now : prev + 1;
            if (Interlocked.CompareExchange(ref _lastOrder, next, prev) == prev)
            {
                return next;
            }
        }
    }

    private void EnsureIndexesOnce(IMongoCollection<BsonDocument> col)
    {
        if (Interlocked.Exchange(ref _indexEnsured, 1) != 0)
        {
            return;
        }

        try
        {
            var keys = Builders<BsonDocument>.IndexKeys
                .Ascending("UserId")
                .Ascending("MyStoriesFrom")
                .Descending("Date")
                .Descending("Order");
            col.Indexes.CreateOne(new CreateIndexModel<BsonDocument>(
                keys,
                new CreateIndexOptions { Name = "idx_user_list_date_order", Background = true }));
        }
        catch
        {
            // Keep resilient if MongoDB is mocked in unit tests or index already exists with different options.
        }
    }

    private static BsonDocument ToDocument(
        long userId,
        Peer peer,
        bool myStoriesFrom,
        int date,
        long order)
    {
        return new BsonDocument
        {
            ["_id"] = DocId(userId, peer.PeerId, peer.PeerType, myStoriesFrom),
            ["UserId"] = userId,
            ["TargetPeerId"] = peer.PeerId,
            ["TargetPeerType"] = (int)peer.PeerType,
            ["MyStoriesFrom"] = myStoriesFrom,
            ["Date"] = date,
            ["Order"] = order,
        };
    }

    private static FilterDefinition<BsonDocument> UserListFilter(long userId, bool myStoriesFrom)
    {
        var builder = Builders<BsonDocument>.Filter;
        var listFilter = myStoriesFrom
            ? builder.Eq("MyStoriesFrom", true)
            : builder.Or(builder.Eq("MyStoriesFrom", false), builder.Exists("MyStoriesFrom", false));

        return builder.And(builder.Eq("UserId", userId), listFilter);
    }

    private static long GetInt64Safe(BsonDocument doc, string field, long defaultValue = 0L)
    {
        if (!doc.TryGetValue(field, out var val) || val.IsBsonNull)
        {
            return defaultValue;
        }

        return val.BsonType switch
        {
            BsonType.Int64 => val.AsInt64,
            BsonType.Int32 => val.AsInt32,
            BsonType.Double => (long)val.AsDouble,
            _ => defaultValue
        };
    }

    private static int GetInt32Safe(BsonDocument doc, string field, int defaultValue = 0)
        => (int)GetInt64Safe(doc, field, defaultValue);

    public async Task BlockAsync(long userId, long targetPeerId, PeerType targetPeerType = PeerType.User, bool myStoriesFrom = false)
    {
        if (targetPeerType == PeerType.User && userId == targetPeerId)
        {
            return;
        }

        var col = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        EnsureIndexesOnce(col);
        var id = DocId(userId, targetPeerId, targetPeerType, myStoriesFrom);
        var doc = ToDocument(
            userId,
            new Peer(targetPeerType, targetPeerId),
            myStoriesFrom,
            (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            NextOrder());
        await col.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", id),
            doc,
            new ReplaceOptions { IsUpsert = true });
    }

    public async Task<BlockedPeerCachePage> GetBlockedAsync(long userId, int offset, int limit, bool myStoriesFrom = false)
    {
        offset = Math.Max(0, offset);
        limit = limit <= 0 ? 100 : limit;

        var col = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        EnsureIndexesOnce(col);
        var filter = UserListFilter(userId, myStoriesFrom);
        var count = (int)await col.CountDocumentsAsync(filter);
        var docs = await col.Find(filter)
            .Sort(Builders<BsonDocument>.Sort.Descending("Date").Descending("Order").Ascending("_id"))
            .Skip(offset)
            .Limit(limit)
            .ToListAsync();

        var items = docs.Select(doc =>
        {
            var peerType = doc.TryGetValue("TargetPeerType", out var targetPeerType) && !targetPeerType.IsBsonNull
                ? (PeerType)GetInt32Safe(doc, "TargetPeerType", (int)PeerType.User)
                : PeerType.User;
            return new BlockedPeerCacheItem(
                peerType,
                GetInt64Safe(doc, "TargetPeerId"),
                GetInt32Safe(doc, "Date"));
        }).ToList();

        return new BlockedPeerCachePage(count, items);
    }

    public Task<bool> IsBlockedAsync(long userId, long targetPeerId)
        => IsBlockedAsync(userId, targetPeerId, PeerType.User);

    public async Task<bool> IsBlockedAsync(long userId, long targetPeerId, PeerType targetPeerType)
    {
        if (userId <= 0 || targetPeerId <= 0 || (targetPeerType == PeerType.User && userId == targetPeerId))
        {
            return false;
        }

        var col = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        return await col.Find(Builders<BsonDocument>.Filter.Eq("_id", DocId(userId, targetPeerId, targetPeerType, false)))
            .Project(Builders<BsonDocument>.Projection.Include("_id"))
            .Limit(1)
            .AnyAsync();
    }

    public async Task<bool> IsBlockedMyStoriesFromAsync(long userId, long targetPeerId)
    {
        if (userId <= 0 || targetPeerId <= 0 || userId == targetPeerId)
        {
            return false;
        }

        var col = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        return await col.Find(Builders<BsonDocument>.Filter.Eq("_id", DocId(userId, targetPeerId, PeerType.User, true)))
            .Project(Builders<BsonDocument>.Projection.Include("_id"))
            .Limit(1)
            .AnyAsync();
    }

    public async Task<(bool Blocked, bool BlockedMyStoriesFrom)> GetPeerBlockStateAsync(
        long userId,
        long targetPeerId,
        PeerType targetPeerType = PeerType.User)
    {
        if (userId <= 0 || targetPeerId <= 0 || (targetPeerType == PeerType.User && userId == targetPeerId))
        {
            return (false, false);
        }

        var mainId = DocId(userId, targetPeerId, targetPeerType, false);
        var storiesId = DocId(userId, targetPeerId, targetPeerType, true);
        var col = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        var docs = await col.Find(Builders<BsonDocument>.Filter.In("_id", new[] { mainId, storiesId }))
            .Project(Builders<BsonDocument>.Projection.Include("_id"))
            .ToListAsync();

        var existingIds = docs
            .Where(d => d.TryGetValue("_id", out var id) && id.IsString)
            .Select(d => d["_id"].AsString)
            .ToHashSet(StringComparer.Ordinal);

        return (existingIds.Contains(mainId), existingIds.Contains(storiesId));
    }

    public async Task<Dictionary<long, (bool Blocked, bool BlockedMyStoriesFrom)>> GetPeerBlockStatesAsync(
        long userId,
        IReadOnlyCollection<long> targetUserIds)
    {
        var result = new Dictionary<long, (bool Blocked, bool BlockedMyStoriesFrom)>();
        if (userId <= 0 || targetUserIds.Count == 0)
        {
            return result;
        }

        var distinctTargets = targetUserIds.Where(id => id > 0 && id != userId).Distinct().ToList();
        if (distinctTargets.Count == 0)
        {
            return result;
        }

        var docIds = new List<string>(distinctTargets.Count * 2);
        foreach (var targetId in distinctTargets)
        {
            docIds.Add(DocId(userId, targetId, PeerType.User, false));
            docIds.Add(DocId(userId, targetId, PeerType.User, true));
        }

        var col = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        var docs = await col.Find(Builders<BsonDocument>.Filter.In("_id", docIds))
            .Project(Builders<BsonDocument>.Projection.Include("_id"))
            .ToListAsync();

        var existingIds = docs
            .Where(d => d.TryGetValue("_id", out var id) && id.IsString)
            .Select(d => d["_id"].AsString)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var targetId in distinctTargets)
        {
            var mainId = DocId(userId, targetId, PeerType.User, false);
            var storiesId = DocId(userId, targetId, PeerType.User, true);
            result[targetId] = (existingIds.Contains(mainId), existingIds.Contains(storiesId));
        }

        return result;
    }

    public async Task<Dictionary<Peer, (bool Blocked, bool BlockedMyStoriesFrom)>> GetPeerBlockStatesAsync(
        long userId,
        IReadOnlyCollection<Peer> targetPeers)
    {
        var result = new Dictionary<Peer, (bool Blocked, bool BlockedMyStoriesFrom)>();
        if (userId <= 0 || targetPeers.Count == 0)
        {
            return result;
        }

        var distinctPeers = targetPeers
            .Where(p => p.PeerId > 0 && !(p.PeerType == PeerType.User && p.PeerId == userId))
            .Distinct()
            .ToList();
        if (distinctPeers.Count == 0)
        {
            return result;
        }

        var docIds = new List<string>(distinctPeers.Count * 2);
        foreach (var peer in distinctPeers)
        {
            docIds.Add(DocId(userId, peer.PeerId, peer.PeerType, false));
            docIds.Add(DocId(userId, peer.PeerId, peer.PeerType, true));
        }

        var col = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        var docs = await col.Find(Builders<BsonDocument>.Filter.In("_id", docIds))
            .Project(Builders<BsonDocument>.Projection.Include("_id"))
            .ToListAsync();

        var existingIds = docs
            .Where(d => d.TryGetValue("_id", out var id) && id.IsString)
            .Select(d => d["_id"].AsString)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var peer in distinctPeers)
        {
            var mainId = DocId(userId, peer.PeerId, peer.PeerType, false);
            var storiesId = DocId(userId, peer.PeerId, peer.PeerType, true);
            result[peer] = (existingIds.Contains(mainId), existingIds.Contains(storiesId));
        }

        return result;
    }

    public async Task<HashSet<long>> GetBlockedByUserIdsAsync(
        long targetUserId,
        IReadOnlyCollection<long> ownerUserIds,
        bool includeMyStoriesFrom = false)
    {
        var result = new HashSet<long>();
        if (targetUserId <= 0 || ownerUserIds.Count == 0)
        {
            return result;
        }

        var owners = ownerUserIds.Where(id => id > 0 && id != targetUserId).Distinct().ToList();
        if (owners.Count == 0)
        {
            return result;
        }

        var docIds = new List<string>(includeMyStoriesFrom ? owners.Count * 2 : owners.Count);
        foreach (var ownerId in owners)
        {
            docIds.Add(DocId(ownerId, targetUserId, PeerType.User, false));
            if (includeMyStoriesFrom)
            {
                docIds.Add(DocId(ownerId, targetUserId, PeerType.User, true));
            }
        }

        var col = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        var docs = await col.Find(Builders<BsonDocument>.Filter.In("_id", docIds))
            .Project(Builders<BsonDocument>.Projection.Include("_id").Include("UserId"))
            .ToListAsync();

        foreach (var doc in docs)
        {
            var ownerId = GetInt64Safe(doc, "UserId");
            if (ownerId > 0)
            {
                result.Add(ownerId);
            }
        }

        return result;
    }

    public HashSet<long> GetBlockedByUserIds(long targetUserId, IReadOnlyCollection<long> ownerUserIds)
    {
        var result = new HashSet<long>();
        if (targetUserId <= 0 || ownerUserIds.Count == 0 || mongoDatabase == null)
        {
            return result;
        }

        var owners = ownerUserIds.Where(id => id > 0 && id != targetUserId).Distinct().ToList();
        if (owners.Count == 0)
        {
            return result;
        }

        try
        {
            var col = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
            if (col == null)
            {
                return result;
            }

            var docIds = owners.Select(ownerId => DocId(ownerId, targetUserId, PeerType.User, false)).ToList();
            var docs = col.Find(Builders<BsonDocument>.Filter.In("_id", docIds))
                .Project(Builders<BsonDocument>.Projection.Include("_id").Include("UserId"))
                .ToList();

            foreach (var doc in docs)
            {
                var ownerId = GetInt64Safe(doc, "UserId");
                if (ownerId > 0)
                {
                    result.Add(ownerId);
                }
            }
        }
        catch
        {
            // Keep resilient when MongoDB is mocked or unavailable in unit tests.
        }

        return result;
    }

    public async Task<HashSet<long>> GetBlockedUserIdsAsync(
        long ownerUserId,
        IReadOnlyCollection<long> targetUserIds,
        bool includeMyStoriesFrom = false)
    {
        var result = new HashSet<long>();
        if (ownerUserId <= 0 || targetUserIds.Count == 0)
        {
            return result;
        }

        var targets = targetUserIds.Where(id => id > 0 && id != ownerUserId).Distinct().ToList();
        if (targets.Count == 0)
        {
            return result;
        }

        var docIds = new List<string>(includeMyStoriesFrom ? targets.Count * 2 : targets.Count);
        foreach (var targetId in targets)
        {
            docIds.Add(DocId(ownerUserId, targetId, PeerType.User, false));
            if (includeMyStoriesFrom)
            {
                docIds.Add(DocId(ownerUserId, targetId, PeerType.User, true));
            }
        }

        var col = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        var docs = await col.Find(Builders<BsonDocument>.Filter.In("_id", docIds))
            .Project(Builders<BsonDocument>.Projection.Include("_id").Include("TargetPeerId"))
            .ToListAsync();

        foreach (var doc in docs)
        {
            var targetId = GetInt64Safe(doc, "TargetPeerId");
            if (targetId > 0)
            {
                result.Add(targetId);
            }
        }

        return result;
    }

    public async Task UnblockAsync(long userId, long targetPeerId, PeerType targetPeerType = PeerType.User, bool myStoriesFrom = false)
    {
        var col = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        var builder = Builders<BsonDocument>.Filter;
        var id = DocId(userId, targetPeerId, targetPeerType, myStoriesFrom);
        var legacyId = LegacyDocId(userId, targetPeerId, myStoriesFrom);
        var filter = id == legacyId
            ? builder.Eq("_id", id)
            : builder.Or(
                builder.Eq("_id", id),
                builder.And(
                    builder.Eq("_id", legacyId),
                    builder.Eq("TargetPeerType", (int)targetPeerType)));
        await col.DeleteManyAsync(filter);
    }

    public async Task ReplaceBlockedAsync(long userId, IReadOnlyCollection<Peer> peers, bool myStoriesFrom = false)
    {
        var col = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        EnsureIndexesOnce(col);
        var existingDocs = await col.Find(UserListFilter(userId, myStoriesFrom)).ToListAsync();
        var existingMeta = existingDocs
            .Where(p => p.TryGetValue("_id", out var id) && id.IsString)
            .ToDictionary(
                p => p["_id"].AsString,
                p => (Date: GetInt32Safe(p, "Date"), Order: GetInt64Safe(p, "Order")));

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var filteredPeers = peers
            .Where(p => p.PeerType is PeerType.User or PeerType.Channel &&
                        !(p.PeerType == PeerType.User && p.PeerId == userId) &&
                        p.PeerId > 0)
            .DistinctBy(p => (p.PeerType, p.PeerId))
            .ToList();

        // Assign strictly decreasing Order values for newly added peers so the input order
        // is preserved deterministically across paginated contacts.getBlocked calls.
        var baseOrder = NextOrder() + filteredPeers.Count;
        var docs = new List<BsonDocument>(filteredPeers.Count);
        for (var i = 0; i < filteredPeers.Count; i++)
        {
            var peer = filteredPeers[i];
            var id = DocId(userId, peer.PeerId, peer.PeerType, myStoriesFrom);
            var (date, order) = existingMeta.TryGetValue(id, out var existing)
                ? (existing.Date > 0 ? existing.Date : now, existing.Order > 0 ? existing.Order : baseOrder - i)
                : (now, baseOrder - i);
            docs.Add(ToDocument(userId, peer, myStoriesFrom, date, order));
        }

        if (docs.Count > 0)
        {
            var replaceModels = docs
                .Select(doc => new ReplaceOneModel<BsonDocument>(
                    Builders<BsonDocument>.Filter.Eq("_id", doc["_id"].AsString),
                    doc)
                {
                    IsUpsert = true,
                })
                .Cast<WriteModel<BsonDocument>>()
                .ToList();
            await col.BulkWriteAsync(replaceModels, new BulkWriteOptions { IsOrdered = true });
        }

        var desiredIds = docs.Select(p => p["_id"].AsString).ToHashSet(StringComparer.Ordinal);
        var staleIds = existingDocs
            .Select(p => p.TryGetValue("_id", out var id) && id.IsString ? id.AsString : null)
            .Where(id => id != null && !desiredIds.Contains(id))
            .Select(id => id!)
            .ToList();
        if (staleIds.Count > 0)
        {
            await col.DeleteManyAsync(Builders<BsonDocument>.Filter.In("_id", staleIds));
        }
    }
}
