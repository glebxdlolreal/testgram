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
        var keys = row["items"].AsBsonArray
            .Where(item => item.AsBsonDocument.GetValue("role", "opened").AsString == "opened")
            .Select(i => MessageId.Create(i["peer_id"].ToInt64(), i["msg_id"].ToInt32()).Value).ToList();
        if (keys.Count == 0) return (row["_id"].ToInt64(), []);
        var posts = (await queries.ProcessAsync(new GetMessagesByIdListQuery(keys)))
            .Where(m => m.Post && !m.IsQuickReplyMessage && m.ToPeerType == PeerType.Channel)
            .ToDictionary(m => MessageId.Create(m.OwnerPeerId, m.MessageId).Value);
        if (!keys.All(posts.ContainsKey)) return null;
        return (row["_id"].ToInt64(), keys.Select(key => posts[key]).ToList());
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
