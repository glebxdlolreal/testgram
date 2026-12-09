using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.HistoryTTL;

public sealed class UserDefaultHistoryTtlDocument
{
    [BsonId]
    public long UserId { get; set; }

    public int Period { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// Persists each user's global auto-delete default TTL (<c>messages.getDefaultHistoryTTL</c> /
/// <c>messages.setDefaultHistoryTTL</c>) in the dedicated <c>user_default_history_ttl</c>
/// MongoDB collection, with read fallback to <see cref="IUserAppService"/> for legacy accounts.
/// See https://corefork.telegram.org/method/messages.setDefaultHistoryTTL
/// </summary>
public interface IUserDefaultHistoryTtlStore
{
    Task<int> GetAsync(long userId, CancellationToken cancellationToken = default);

    Task SetAsync(long userId, int period, CancellationToken cancellationToken = default);
}

public sealed class UserDefaultHistoryTtlStore(
    IMongoDatabase mongoDatabase,
    IUserAppService userAppService)
    : IUserDefaultHistoryTtlStore, ITransientDependency
{
    public const string CollectionName = "user_default_history_ttl";

    private IMongoCollection<UserDefaultHistoryTtlDocument> Collection =>
        mongoDatabase.GetCollection<UserDefaultHistoryTtlDocument>(CollectionName);

    public async Task<int> GetAsync(long userId, CancellationToken cancellationToken = default)
    {
        if (userId <= 0)
        {
            return 0;
        }

        var doc = await Collection
            .Find(Builders<UserDefaultHistoryTtlDocument>.Filter.Eq(p => p.UserId, userId))
            .FirstOrDefaultAsync(cancellationToken);

        if (doc != null)
        {
            return Math.Max(0, doc.Period);
        }

        var user = await userAppService.GetAsync((long?)userId);
        return Math.Max(0, user?.DefaultHistoryTTL ?? 0);
    }

    public Task SetAsync(long userId, int period, CancellationToken cancellationToken = default)
    {
        var filter = Builders<UserDefaultHistoryTtlDocument>.Filter.Eq(p => p.UserId, userId);
        var update = Builders<UserDefaultHistoryTtlDocument>.Update
            .Set(p => p.UserId, userId)
            .Set(p => p.Period, period)
            .Set(p => p.UpdatedAt, DateTime.UtcNow);

        return Collection.UpdateOneAsync(filter, update, new UpdateOptions { IsUpsert = true }, cancellationToken);
    }
}
