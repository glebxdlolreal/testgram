using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.ApiApps;

namespace MyTelegram.Messenger.Services.ApiApps;

public interface IAuthorizationTtlStore
{
    Task<int> GetTtlDaysAsync(long userId, CancellationToken cancellationToken = default);
    Task SetTtlDaysAsync(long userId, int ttlDays, CancellationToken cancellationToken = default);
}

/// <summary>
/// Persists the per-account inactive-session TTL (<c>account.setAuthorizationTTL</c> /
/// <c>account.getAuthorizations.authorization_ttl_days</c>), defaulting to 180 days like Telegram.
/// </summary>
public sealed class AuthorizationTtlStore(IMongoDatabase database) : IAuthorizationTtlStore, ISingletonDependency
{
    private IMongoCollection<BsonDocument> Collection =>
        database.GetCollection<BsonDocument>(ApiAppConsts.AuthorizationSettingsCollectionName);

    public async Task<int> GetTtlDaysAsync(long userId, CancellationToken cancellationToken = default)
    {
        var doc = await Collection
            .Find(Builders<BsonDocument>.Filter.Eq("_id", userId))
            .FirstOrDefaultAsync(cancellationToken);

        if (doc != null && doc.TryGetValue("AuthorizationTtlDays", out var val) && val.IsNumeric)
        {
            var days = val.ToInt32();
            if (days is >= ApiAppConsts.MinAuthorizationTtlDays and <= ApiAppConsts.MaxAuthorizationTtlDays)
            {
                return days;
            }
        }

        return ApiAppConsts.DefaultAuthorizationTtlDays;
    }

    public async Task SetTtlDaysAsync(long userId, int ttlDays, CancellationToken cancellationToken = default)
    {
        var update = Builders<BsonDocument>.Update
            .Set("AuthorizationTtlDays", ttlDays)
            .Set("UpdatedAt", DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        await Collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", userId),
            update,
            new UpdateOptions { IsUpsert = true },
            cancellationToken);
    }
}
