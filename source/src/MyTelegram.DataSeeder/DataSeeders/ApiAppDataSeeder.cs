using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.ApiApps;

namespace MyTelegram.DataSeeder.DataSeeders;

/// <summary>
/// Creates indexes on <c>api_apps</c>, initializes the <c>api_app_id</c> counter, and seeds the
/// built-in official Testgram/Telegram client applications.
/// </summary>
public sealed class ApiAppDataSeeder(
    IMongoDatabase database,
    ILogger<ApiAppDataSeeder> logger) : IDataSeeder, ITransientDependency
{
    public async Task SeedAsync()
    {
        var collection = database.GetCollection<BsonDocument>(ApiAppConsts.CollectionName);

        await collection.Indexes.CreateManyAsync(
        [
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("ApiId"),
                new CreateIndexOptions { Name = "ux_api_apps_api_id", Unique = true }),
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("ShortNameNormalized"),
                new CreateIndexOptions { Name = "ux_api_apps_shortname", Unique = true }),
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("OwnerUserId"),
                new CreateIndexOptions<BsonDocument>
                {
                    Name = "ux_api_apps_owner_user_id",
                    Unique = true,
                    PartialFilterExpression = Builders<BsonDocument>.Filter.Gt("OwnerUserId", 0L)
                })
        ]);

        var counters = database.GetCollection<BsonDocument>("counters");
        await counters.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", ApiAppConsts.CounterId),
            Builders<BsonDocument>.Update.SetOnInsert("seq", ApiAppConsts.InitialAllocatedApiId),
            new UpdateOptions { IsUpsert = true });

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var seed in OfficialApiAppsCatalog.DefaultApps)
        {
            var update = Builders<BsonDocument>.Update
                .SetOnInsert("_id", $"app-{seed.ApiId}")
                .SetOnInsert("ApiId", seed.ApiId)
                .SetOnInsert("ApiHash", seed.ApiHash)
                .SetOnInsert("OwnerUserId", 0L)
                .SetOnInsert("Title", seed.Title)
                .SetOnInsert("ShortName", seed.ShortName)
                .SetOnInsert("ShortNameNormalized", ApiAppValidator.NormalizeShortName(seed.ShortName))
                .SetOnInsert("Url", string.Empty)
                .SetOnInsert("Platform", seed.Platform)
                .SetOnInsert("Description", string.Empty)
                .SetOnInsert("IsOfficial", true)
                .SetOnInsert("CanSignUp", seed.CanSignUp)
                .SetOnInsert("IsPublishedFlood", seed.IsPublishedFlood)
                .SetOnInsert("IsRevoked", false)
                .SetOnInsert("CreatedAt", now)
                .SetOnInsert("UpdatedAt", now);

            await collection.UpdateOneAsync(
                Builders<BsonDocument>.Filter.Eq("ApiId", seed.ApiId),
                update,
                new UpdateOptions { IsUpsert = true });
        }

        logger.LogInformation("Seeded {Count} official API apps", OfficialApiAppsCatalog.DefaultApps.Count);
    }
}
