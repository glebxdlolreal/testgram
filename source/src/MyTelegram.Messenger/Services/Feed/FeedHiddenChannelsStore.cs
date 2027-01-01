using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Feed;

public interface IFeedHiddenChannelsStore
{
    Task SetAsync(long userId, long channelId, bool hidden, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<long>> GetHiddenIdsAsync(long userId, CancellationToken cancellationToken = default);
    Task<(long ChannelId, long HiddenAt)[]> GetPageAsync(long userId, long? afterHiddenAt,
        long? afterChannelId, int limit, IReadOnlyCollection<long>? channelIds = null,
        CancellationToken cancellationToken = default);
    Task RemoveAsync(long userId, IReadOnlyCollection<long> channelIds, CancellationToken cancellationToken = default);
    Task<long> CountAsync(long userId, IReadOnlyCollection<long>? channelIds = null,
        CancellationToken cancellationToken = default);
}

internal sealed class FeedHiddenChannelsStore(IMongoDatabase database) : IFeedHiddenChannelsStore, ITransientDependency
{
    private const string CollectionName = "feed_hidden_channels";
    private IMongoCollection<BsonDocument> Collection => database.GetCollection<BsonDocument>(CollectionName);

    public async Task SetAsync(long userId, long channelId, bool hidden, CancellationToken cancellationToken = default)
    {
        var filter = Builders<BsonDocument>.Filter.Eq("_id", $"{userId}:{channelId}");
        if (!hidden) { await Collection.DeleteOneAsync(filter, cancellationToken); return; }
        if (await CountAsync(userId, cancellationToken: cancellationToken) >= 1000 &&
            !await Collection.Find(filter).AnyAsync(cancellationToken))
            new RpcError(400, "HIDDEN_CHANNELS_LIMIT").ThrowRpcError();
        await Collection.UpdateOneAsync(filter, Builders<BsonDocument>.Update
                .Set("user_id", userId).Set("channel_id", channelId)
                .Set("hidden_at", DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
            new UpdateOptions { IsUpsert = true }, cancellationToken);
    }

    public async Task<IReadOnlyCollection<long>> GetHiddenIdsAsync(long userId, CancellationToken cancellationToken = default)
    {
        var rows = await Collection.Find(Builders<BsonDocument>.Filter.Eq("user_id", userId))
            .ToListAsync(cancellationToken);
        return rows.Where(x => x.TryGetValue("channel_id", out _))
            .Select(x => x["channel_id"].ToInt64())
            .ToArray();
    }

    public async Task<(long ChannelId, long HiddenAt)[]> GetPageAsync(long userId, long? afterHiddenAt,
        long? afterChannelId, int limit, IReadOnlyCollection<long>? channelIds = null,
        CancellationToken cancellationToken = default)
    {
        var filter = Builders<BsonDocument>.Filter.Eq("user_id", userId);
        if (channelIds != null)
        {
            if (channelIds.Count == 0) return [];
            filter &= Builders<BsonDocument>.Filter.In("channel_id", channelIds);
        }
        if (afterHiddenAt.HasValue && afterChannelId.HasValue)
            filter &= Builders<BsonDocument>.Filter.Or(Builders<BsonDocument>.Filter.Lt("hidden_at", afterHiddenAt.Value), Builders<BsonDocument>.Filter.And(Builders<BsonDocument>.Filter.Eq("hidden_at", afterHiddenAt.Value), Builders<BsonDocument>.Filter.Lt("channel_id", afterChannelId.Value)));
        var rows = await Collection.Find(filter).SortByDescending(x => x["hidden_at"]).ThenByDescending(x => x["channel_id"]).Limit(limit).ToListAsync(cancellationToken);
        return rows.Select(x => (x["channel_id"].ToInt64(), x["hidden_at"].ToInt64())).ToArray();
    }

    public Task RemoveAsync(long userId, IReadOnlyCollection<long> channelIds, CancellationToken cancellationToken = default)
    {
        if (channelIds.Count == 0) return Task.CompletedTask;
        return Collection.DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("user_id", userId) &
            Builders<BsonDocument>.Filter.In("channel_id", channelIds), cancellationToken);
    }

    public Task<long> CountAsync(long userId, IReadOnlyCollection<long>? channelIds = null,
        CancellationToken cancellationToken = default)
    {
        var filter = Builders<BsonDocument>.Filter.Eq("user_id", userId);
        if (channelIds != null)
        {
            if (channelIds.Count == 0) return Task.FromResult(0L);
            filter &= Builders<BsonDocument>.Filter.In("channel_id", channelIds);
        }
        return Collection.CountDocumentsAsync(filter, cancellationToken: cancellationToken);
    }
}
