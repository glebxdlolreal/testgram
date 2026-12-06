using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Impl;

public class PrivateChatNoForwardsService(IMongoDatabase mongoDatabase)
    : IPrivateChatNoForwardsService, ISingletonDependency
{
    private const string CollectionName = "private_chat_noforwards";
    private const string ConsumedRequestsCollectionName = "private_chat_noforwards_consumed_requests";

    private IMongoCollection<PrivateChatNoForwardsDocument> Collection =>
        mongoDatabase.GetCollection<PrivateChatNoForwardsDocument>(CollectionName);

    private IMongoCollection<BsonDocument> ConsumedRequestsCollection =>
        mongoDatabase.GetCollection<BsonDocument>(ConsumedRequestsCollectionName);

    private static (long min, long max) NormalizePair(long userIdA, long userIdB) =>
        userIdA < userIdB ? (userIdA, userIdB) : (userIdB, userIdA);

    public async Task<PrivateChatNoForwardsState> GetStateAsync(
        long userIdA,
        long userIdB,
        CancellationToken cancellationToken = default)
    {
        if (userIdA <= 0 || userIdB <= 0 || userIdA == userIdB)
        {
            return new PrivateChatNoForwardsState(false, 0);
        }

        var (min, max) = NormalizePair(userIdA, userIdB);
        var canonicalFilter = Builders<PrivateChatNoForwardsDocument>.Filter.And(
            Builders<PrivateChatNoForwardsDocument>.Filter.Eq(x => x.UserId1, min),
            Builders<PrivateChatNoForwardsDocument>.Filter.Eq(x => x.UserId2, max));

        var canonical = await Collection.Find(canonicalFilter).FirstOrDefaultAsync(cancellationToken);
        if (canonical != null)
        {
            if (!canonical.Enabled)
            {
                return new PrivateChatNoForwardsState(false, 0);
            }

            var enabledBy = canonical.EnabledByUserId > 0 ? canonical.EnabledByUserId : canonical.OwnerUserId;
            return new PrivateChatNoForwardsState(true, enabledBy);
        }

        var legacyFilter = Builders<PrivateChatNoForwardsDocument>.Filter.And(
            Builders<PrivateChatNoForwardsDocument>.Filter.Eq(x => x.Enabled, true),
            Builders<PrivateChatNoForwardsDocument>.Filter.Or(
                Builders<PrivateChatNoForwardsDocument>.Filter.And(
                    Builders<PrivateChatNoForwardsDocument>.Filter.Eq(x => x.OwnerUserId, min),
                    Builders<PrivateChatNoForwardsDocument>.Filter.Eq(x => x.PeerUserId, max)),
                Builders<PrivateChatNoForwardsDocument>.Filter.And(
                    Builders<PrivateChatNoForwardsDocument>.Filter.Eq(x => x.OwnerUserId, max),
                    Builders<PrivateChatNoForwardsDocument>.Filter.Eq(x => x.PeerUserId, min))));

        var legacy = await Collection
            .Find(legacyFilter)
            .SortBy(x => x.UpdatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        return legacy != null
            ? new PrivateChatNoForwardsState(true, legacy.OwnerUserId)
            : new PrivateChatNoForwardsState(false, 0);
    }

    public async Task<bool> IsProtectedAsync(
        long userIdA,
        long userIdB,
        CancellationToken cancellationToken = default)
    {
        var state = await GetStateAsync(userIdA, userIdB, cancellationToken);
        return state.Enabled;
    }

    public async Task SetEnabledAsync(
        long actorUserId,
        long peerUserId,
        bool enabled,
        int now,
        CancellationToken cancellationToken = default)
    {
        if (actorUserId <= 0 || peerUserId <= 0 || actorUserId == peerUserId)
        {
            return;
        }

        var (min, max) = NormalizePair(actorUserId, peerUserId);
        var filter = Builders<PrivateChatNoForwardsDocument>.Filter.And(
            Builders<PrivateChatNoForwardsDocument>.Filter.Eq(x => x.UserId1, min),
            Builders<PrivateChatNoForwardsDocument>.Filter.Eq(x => x.UserId2, max));

        var update = Builders<PrivateChatNoForwardsDocument>.Update
            .Set(x => x.UserId1, min)
            .Set(x => x.UserId2, max)
            .Set(x => x.Enabled, enabled)
            .Set(x => x.EnabledByUserId, enabled ? actorUserId : 0L)
            .Set(x => x.UpdatedAt, now)
            .Unset(x => x.OwnerUserId)
            .Unset(x => x.PeerUserId);

        try
        {
            await Collection.UpdateOneAsync(filter, update, new UpdateOptions { IsUpsert = true }, cancellationToken);
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            await Collection.UpdateOneAsync(filter, update, new UpdateOptions { IsUpsert = false }, cancellationToken);
        }

        var legacyFilter = Builders<PrivateChatNoForwardsDocument>.Filter.And(
            Builders<PrivateChatNoForwardsDocument>.Filter.Or(
                Builders<PrivateChatNoForwardsDocument>.Filter.Exists(x => x.UserId1, false),
                Builders<PrivateChatNoForwardsDocument>.Filter.Eq(x => x.UserId1, 0L)),
            Builders<PrivateChatNoForwardsDocument>.Filter.Or(
                Builders<PrivateChatNoForwardsDocument>.Filter.And(
                    Builders<PrivateChatNoForwardsDocument>.Filter.Eq(x => x.OwnerUserId, min),
                    Builders<PrivateChatNoForwardsDocument>.Filter.Eq(x => x.PeerUserId, max)),
                Builders<PrivateChatNoForwardsDocument>.Filter.And(
                    Builders<PrivateChatNoForwardsDocument>.Filter.Eq(x => x.OwnerUserId, max),
                    Builders<PrivateChatNoForwardsDocument>.Filter.Eq(x => x.PeerUserId, min))));

        await Collection.DeleteManyAsync(legacyFilter, cancellationToken);
    }

    public async Task<bool> TryClaimRequestAsync(
        long ownerUserId,
        int requestMsgId,
        int now,
        CancellationToken cancellationToken = default)
    {
        var doc = new BsonDocument
        {
            ["_id"] = $"{ownerUserId}_{requestMsgId}",
            ["OwnerUserId"] = ownerUserId,
            ["RequestMsgId"] = requestMsgId,
            ["ConsumedAt"] = now
        };

        try
        {
            await ConsumedRequestsCollection.InsertOneAsync(doc, cancellationToken: cancellationToken);
            return true;
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }
}
