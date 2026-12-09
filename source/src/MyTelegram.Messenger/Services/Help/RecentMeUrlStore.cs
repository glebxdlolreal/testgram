using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Help;

[BsonIgnoreExtraElements]
public sealed class RecentMeUrlDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    public long UserId { get; set; }
    public string Referer { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// Supported kinds: <c>"user"</c>, <c>"chat"</c>, <c>"channel"</c>, <c>"chat_invite"</c>,
    /// <c>"unknown"</c>.
    /// </summary>
    public string Type { get; set; } = "unknown";

    public long? PeerId { get; set; }
    public string? ChatTitle { get; set; }
    public int? ParticipantsCount { get; set; }
    public bool IsBroadcast { get; set; }
    public bool IsPublic { get; set; }
    public bool IsMegagroup { get; set; }
    public int Date { get; set; }
}

public interface IRecentMeUrlStore
{
    Task RecordAsync(RecentMeUrlDocument doc);
    Task<IReadOnlyList<RecentMeUrlDocument>> GetAsync(long userId, string? referer, int limit = 50);
}

public sealed class RecentMeUrlStore(IMongoDatabase mongoDatabase) : IRecentMeUrlStore, ITransientDependency
{
    public const string CollectionName = "recent_me_urls";

    private IMongoCollection<RecentMeUrlDocument> Collection =>
        mongoDatabase.GetCollection<RecentMeUrlDocument>(CollectionName);

    public async Task RecordAsync(RecentMeUrlDocument doc)
    {
        if (string.IsNullOrWhiteSpace(doc.Url))
        {
            return;
        }

        doc.Referer = (doc.Referer ?? string.Empty).Trim();
        doc.Url = doc.Url.Trim();
        if (doc.Date <= 0)
        {
            doc.Date = DateTime.UtcNow.ToTimestamp();
        }

        if (string.IsNullOrWhiteSpace(doc.Id))
        {
            doc.Id = $"{doc.UserId}:{doc.Referer}:{doc.Url}";
        }

        await Collection.ReplaceOneAsync(
            x => x.Id == doc.Id,
            doc,
            new ReplaceOptions { IsUpsert = true });
    }

    public async Task<IReadOnlyList<RecentMeUrlDocument>> GetAsync(long userId, string? referer, int limit = 50)
    {
        var normalizedReferer = (referer ?? string.Empty).Trim();
        var clampedLimit = Math.Clamp(limit, 1, 100);
        var f = Builders<RecentMeUrlDocument>.Filter;

        FilterDefinition<RecentMeUrlDocument> filter;
        if (!string.IsNullOrEmpty(normalizedReferer))
        {
            filter = userId > 0
                ? f.Or(f.Eq(x => x.Referer, normalizedReferer), f.Eq(x => x.UserId, userId))
                : f.Eq(x => x.Referer, normalizedReferer);
        }
        else if (userId > 0)
        {
            filter = f.Eq(x => x.UserId, userId);
        }
        else
        {
            return [];
        }

        return await Collection.Find(filter)
            .SortByDescending(x => x.Date)
            .Limit(clampedLimit)
            .ToListAsync();
    }
}
