using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Feed;

internal sealed class FeedRecommendations(IMongoDatabase database, IIdGenerator ids, IQueryProcessor queries)
    : ITransientDependency
{
    private const int MaximumServedPosts = 5_000;
    internal const string Collection = "feed_recommendations";
    internal const string ServedCollection = "feed_for_you_served";
    private IMongoCollection<BsonDocument> Rows => database.GetCollection<BsonDocument>(Collection);
    private IMongoCollection<BsonDocument> ServedRows => database.GetCollection<BsonDocument>(ServedCollection);

    public static string Scope(string? query, int limit, IEnumerable<long> channels, IEnumerable<int> interests)
    {
        var key = $"{limit}:{string.Join(',', channels.Order())}:{string.Join(',', interests.Order())}:{query?.Trim()}";
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
    }

    public static string ServedScope(string? query)
    {
        var key = string.IsNullOrWhiteSpace(query) ? "feed" : $"search:{query.Trim().ToLowerInvariant()}";
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
    }

    public async Task<(long Id, List<IMessageReadModel> Messages)?> RecentAsync(long userId, string scope)
    {
        var now = DateTime.UtcNow;
        var filter = Builders<BsonDocument>.Filter;
        var row = await Rows.Find(filter.Eq("user_id", userId) & filter.Eq("scope", scope) &
                filter.Gt("created_at", now.AddMinutes(-15)) & filter.Gt("expires_at", now))
            .SortByDescending(x => x["created_at"]).FirstOrDefaultAsync();
        if (row == null) return null;
        if (!row.TryGetValue("items", out var itemsValue) || !itemsValue.IsBsonArray ||
            !row.TryGetValue("_id", out var recommendationId) ||
            !FeedBsonValues.TryGetInt64(recommendationId, out var id))
            return null;
        var keys = new List<string>();
        foreach (var item in itemsValue.AsBsonArray)
        {
            if (!item.IsBsonDocument) continue;
            var document = item.AsBsonDocument;
            if (!document.GetValue("role", "opened").IsString ||
                document.GetValue("role", "opened").AsString != "opened" ||
                !document.TryGetValue("peer_id", out var peerId) || !FeedBsonValues.TryGetInt64(peerId, out var peer) ||
                !document.TryGetValue("msg_id", out var messageId) || !FeedBsonValues.TryGetInt32(messageId, out var message))
                continue;
            keys.Add(MessageId.Create(peer, message).Value);
        }
        if (keys.Count == 0) return (id, []);
        var posts = (await queries.ProcessAsync(new GetMessagesByIdListQuery(keys)))
            .Where(m => m.Post && !m.IsQuickReplyMessage && m.ToPeerType == PeerType.Channel)
            .ToDictionary(m => MessageId.Create(m.OwnerPeerId, m.MessageId).Value);
        if (!keys.All(posts.ContainsKey)) return null;
        return (id, keys.Select(key => posts[key]).ToList());
    }

    public async Task<long> SaveAsync(long userId, string scope, bool refresh,
        IReadOnlyCollection<IMessageReadModel> posts, IReadOnlyCollection<IMessageReadModel> neighbours)
    {
        var id = await ids.NextLongIdAsync(IdType.FeedRecommendationId);
        var now = DateTime.UtcNow;
        var openedKeys = posts.Select(post => (post.OwnerPeerId, post.MessageId)).ToHashSet();
        var items = posts.Select(post => new BsonDocument
            {
                ["peer_id"] = post.OwnerPeerId, ["msg_id"] = post.MessageId, ["role"] = "opened"
            })
            .Concat(neighbours.Where(post => !openedKeys.Contains((post.OwnerPeerId, post.MessageId)))
                .DistinctBy(post => (post.OwnerPeerId, post.MessageId))
                .Select(post => new BsonDocument
                {
                    ["peer_id"] = post.OwnerPeerId, ["msg_id"] = post.MessageId, ["role"] = "neighbour"
                }));
        await Rows.InsertOneAsync(new BsonDocument
        {
            ["_id"] = id, ["user_id"] = userId, ["scope"] = scope,
            ["created_at"] = now, ["expires_at"] = now.AddDays(2), ["refresh"] = refresh,
            ["items"] = new BsonArray(items)
        });
        return id;
    }

    public async Task<HashSet<(long PeerId, int MessageId)>> GetServedAsync(long userId, string scope)
    {
        var baseId = ServedId(userId, scope);
        var baseFilter = Builders<BsonDocument>.Filter.Eq("_id", baseId);
        var control = await ServedRows.Find(baseFilter).FirstOrDefaultAsync();
        if (control?.GetValue("reset_pending", false) == true)
        {
            await ServedRows.DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("user_id", userId) &
                                             Builders<BsonDocument>.Filter.Eq("scope", scope));
            await ServedRows.UpdateOneAsync(baseFilter, Builders<BsonDocument>.Update.Set("served", new BsonArray())
                .Unset("reset_pending").Set("updated_at", DateTime.UtcNow));
            return [];
        }

        var rows = await ServedRows.Find(Builders<BsonDocument>.Filter.Or(
                baseFilter,
                Builders<BsonDocument>.Filter.Eq("user_id", userId) &
                Builders<BsonDocument>.Filter.Eq("scope", scope)))
            .Project(Builders<BsonDocument>.Projection.Include("served.peer_id").Include("served.msg_id"))
            .ToListAsync();
        var served = new HashSet<(long PeerId, int MessageId)>();
        foreach (var value in rows.Where(row => row.TryGetValue("served", out var array) && array.IsBsonArray)
                     .SelectMany(row => row["served"].AsBsonArray))
        {
            if (!value.IsBsonDocument) continue;
            var document = value.AsBsonDocument;
            if (document.TryGetValue("peer_id", out var peerId) && FeedBsonValues.TryGetInt64(peerId, out var peer) &&
                document.TryGetValue("msg_id", out var messageId) && FeedBsonValues.TryGetInt32(messageId, out var message))
                served.Add((peer, message));
        }

        return served;
    }

    public async Task ClearServedAsync(long userId, string scope, bool onNextRequest = false)
    {
        var filter = Builders<BsonDocument>.Filter.Eq("user_id", userId) &
                     Builders<BsonDocument>.Filter.Eq("scope", scope);
        if (!onNextRequest)
            await ServedRows.DeleteManyAsync(filter);
        await ServedRows.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", ServedId(userId, scope)),
            Builders<BsonDocument>.Update.Set("served", new BsonArray()).Set("reset_pending", onNextRequest)
                .Set("updated_at", DateTime.UtcNow),
            new UpdateOptions { IsUpsert = true });
    }

    public async Task MarkServedAsync(long userId, string scope, IReadOnlyCollection<IMessageReadModel> posts)
    {
        var uniquePosts = posts.DistinctBy(post => (post.OwnerPeerId, post.MessageId))
            .OrderBy(post => post.OwnerPeerId).ThenBy(post => post.MessageId).ToArray();
        foreach (var batch in uniquePosts.Chunk(MaximumServedPosts))
        {
            var batchKey = string.Join(',', batch.Select(post => $"{post.OwnerPeerId}:{post.MessageId}"));
            var batchId = $"{ServedId(userId, scope)}:batch:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(batchKey)))}";
            var row = new BsonDocument
            {
                ["_id"] = batchId,
                ["user_id"] = userId,
                ["scope"] = scope,
                ["updated_at"] = DateTime.UtcNow,
                ["served"] = new BsonArray(batch.Select(post => (BsonValue)new BsonDocument
                {
                    ["peer_id"] = post.OwnerPeerId,
                    ["msg_id"] = post.MessageId
                }))
            };
            await ServedRows.ReplaceOneAsync(Builders<BsonDocument>.Filter.Eq("_id", batchId), row,
                new ReplaceOptions { IsUpsert = true });
        }
    }

    private static string ServedId(long userId, string scope) => $"{userId}:{scope}";
}
