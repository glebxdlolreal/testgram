using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Feed;

internal sealed class FeedRecommendations(IMongoDatabase database, IIdGenerator ids, IQueryProcessor queries)
    : ITransientDependency
{
    internal const string Collection = "feed_recommendations";
    private IMongoCollection<BsonDocument> Rows => database.GetCollection<BsonDocument>(Collection);

    public static string Scope(string? query, int limit, IEnumerable<long> channels, IEnumerable<int> interests)
    {
        var key = $"{limit}:{string.Join(',', channels.Order())}:{string.Join(',', interests.Order())}:{query?.Trim()}";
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
}
