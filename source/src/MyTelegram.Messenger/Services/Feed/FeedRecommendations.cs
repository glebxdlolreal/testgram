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

    public static string ServedScope(string? query, IEnumerable<long> channels, IEnumerable<int> interests)
    {
        var key = $"{string.Join(',', channels.Order())}:{string.Join(',', interests.Order())}:{query?.Trim()}";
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

    public async Task<(HashSet<(long PeerId, int MessageId)> Posts, FeedCursor? RefreshCursor)> GetServedStateAsync(
        long userId, string scope)
    {
        var row = await ServedRows.Find(Builders<BsonDocument>.Filter.Eq("_id", ServedId(userId, scope)))
            .Project(Builders<BsonDocument>.Projection.Include("served.peer_id").Include("served.msg_id")
                .Include("refresh_cursor"))
            .FirstOrDefaultAsync();
        if (row == null || !row.TryGetValue("served", out var value) || !value.IsBsonArray)
            return ([], ReadRefreshCursor(row));

        var served = new HashSet<(long PeerId, int MessageId)>();
        foreach (var item in value.AsBsonArray)
        {
            if (!item.IsBsonDocument) continue;
            var document = item.AsBsonDocument;
            if (document.TryGetValue("peer_id", out var peerId) && FeedBsonValues.TryGetInt64(peerId, out var peer) &&
                document.TryGetValue("msg_id", out var messageId) && FeedBsonValues.TryGetInt32(messageId, out var message))
                served.Add((peer, message));
        }

        return (served, ReadRefreshCursor(row));
    }

    public async Task<HashSet<(long PeerId, int MessageId)>> GetServedAsync(long userId, string scope) =>
        (await GetServedStateAsync(userId, scope)).Posts;

    public Task ClearServedAsync(long userId, string scope) => ServedRows.UpdateOneAsync(
        Builders<BsonDocument>.Filter.Eq("_id", ServedId(userId, scope)),
        Builders<BsonDocument>.Update.Set("served", new BsonArray()).Unset("refresh_cursor")
            .Set("updated_at", DateTime.UtcNow),
        new UpdateOptions { IsUpsert = true });

    public async Task MarkServedAsync(long userId, string scope, IReadOnlyCollection<IMessageReadModel> posts)
    {
        if (posts.Count == 0)
            return;

        var served = posts.DistinctBy(post => (post.OwnerPeerId, post.MessageId))
            .Select(post => (BsonValue)new BsonDocument
            {
                ["peer_id"] = post.OwnerPeerId,
                ["msg_id"] = post.MessageId,
                ["date"] = post.Date
            })
            .ToArray();
        var combined = new BsonDocument("$setUnion", new BsonArray
        {
            new BsonDocument("$ifNull", new BsonArray { "$served", new BsonArray() }),
            new BsonArray(served)
        });
        var sorted = new BsonDocument("$sortArray", new BsonDocument
        {
            ["input"] = combined,
            ["sortBy"] = new BsonDocument("date", -1)
        });
        var oldestPost = posts.OrderBy(post => post.Date).ThenBy(post => post.OwnerPeerId)
            .ThenBy(post => post.MessageId).First();
        var cursor = new BsonDocument
        {
            ["date"] = oldestPost.Date,
            ["peer_id"] = oldestPost.OwnerPeerId,
            ["msg_id"] = oldestPost.MessageId
        };
        var previousCursor = new BsonDocument("$ifNull", new BsonArray { "$refresh_cursor", cursor });
        var pipeline = new[]
        {
            new BsonDocument("$set", new BsonDocument
            {
                ["served"] = new BsonDocument("$slice", new BsonArray { sorted, MaximumServedPosts }),
                ["refresh_cursor"] = new BsonDocument("$min", new BsonArray { previousCursor, cursor }),
                ["updated_at"] = DateTime.UtcNow
            })
        };
        await ServedRows.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", ServedId(userId, scope)),
            new PipelineUpdateDefinition<BsonDocument>(pipeline),
            new UpdateOptions { IsUpsert = true });
    }

    private static FeedCursor? ReadRefreshCursor(BsonDocument? row)
    {
        if (row == null || !row.TryGetValue("refresh_cursor", out var value) || !value.IsBsonDocument)
            return null;
        var cursor = value.AsBsonDocument;
        if (!cursor.TryGetValue("date", out var date) || !FeedBsonValues.TryGetInt32(date, out var dateValue) ||
            !cursor.TryGetValue("peer_id", out var peerId) || !FeedBsonValues.TryGetInt64(peerId, out var peerValue) ||
            !cursor.TryGetValue("msg_id", out var messageId) || !FeedBsonValues.TryGetInt32(messageId, out var messageValue))
            return null;
        return new FeedCursor(dateValue, peerValue, messageValue);
    }

    private static string ServedId(long userId, string scope) => $"{userId}:{scope}";
}
