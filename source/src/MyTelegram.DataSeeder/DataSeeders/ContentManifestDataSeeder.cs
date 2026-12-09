using System.Text.Json;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.DataSeeder.DataSeeders;

/// <summary>
/// Idempotent, opt-in content &amp; index seeder controlled by <c>App:AutoSeedContent</c> (default <c>false</c>).
/// When enabled, it safely creates missing MongoDB indexes on application collections (never touching
/// <c>eventflow-*</c> collections) and upserts missing manifest entries via <c>$setOnInsert</c> so
/// existing operator or user data is never overwritten.
/// </summary>
public sealed class ContentManifestDataSeeder(
    IMongoDatabase database,
    IOptions<MyTelegramDataSeederOptions> options,
    ILogger<ContentManifestDataSeeder> logger)
    : IDataSeeder, ITransientDependency
{
    public const string ManifestMetadataCollection = "content_manifests";

    public async Task SeedAsync()
    {
        var opts = options.Value;
        if (!opts.AutoSeedContent)
        {
            logger.LogDebug("App:AutoSeedContent is false; skipping ContentManifestDataSeeder.");
            return;
        }

        await EnsureAppIndexesAsync();
        await SeedDefaultManifestEntriesAsync();

        if (!string.IsNullOrWhiteSpace(opts.ContentManifestPath))
        {
            await SeedManifestFileAsync(opts.ContentManifestPath);
        }

        logger.LogInformation("ContentManifestDataSeeder completed idempotently.");
    }

    internal async Task EnsureAppIndexesAsync(CancellationToken cancellationToken = default)
    {
        // call_sessions indexes (mirrors scripts/setup_call_indexes.js)
        await EnsureIndexesSafeAsync("call_sessions",
        [
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("CallId").Ascending("AccessHash"),
                new CreateIndexOptions { Name = "idx_callid_accesshash", Unique = true }),
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("CallerId").Descending("Date"),
                new CreateIndexOptions { Name = "idx_callerid_date" }),
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("CalleeId").Descending("Date"),
                new CreateIndexOptions { Name = "idx_calleeid_date" }),
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("State").Descending("Date"),
                new CreateIndexOptions { Name = "idx_state_date" })
        ], cancellationToken);

        // group_calls, donors, messages, per-user send_as, call_logs
        await EnsureIndexesSafeAsync("group_calls",
        [
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("Active").Ascending("ScheduleDate"),
                new CreateIndexOptions { Name = "idx_group_calls_active_schedule" }),
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("PeerType").Ascending("PeerId").Ascending("Active"),
                new CreateIndexOptions { Name = "idx_group_calls_peer_active" })
        ], cancellationToken);

        await EnsureIndexesSafeAsync("group_call_donors",
        [
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("CallId").Descending("Stars"),
                new CreateIndexOptions { Name = "idx_group_call_donors_call_stars" })
        ], cancellationToken);

        await EnsureIndexesSafeAsync("group_call_messages",
        [
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("CallId").Ascending("MessageId"),
                new CreateIndexOptions { Name = "idx_group_call_messages_call_msg" })
        ], cancellationToken);

        await EnsureIndexesSafeAsync("group_call_user_send_as",
        [
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("CallId").Ascending("UserId"),
                new CreateIndexOptions { Name = "idx_group_call_user_send_as_call_user", Unique = true })
        ], cancellationToken);

        await EnsureIndexesSafeAsync("call_logs",
        [
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("CallId").Ascending("UserId"),
                new CreateIndexOptions { Name = "idx_call_logs_call_user", Unique = true })
        ], cancellationToken);

        await EnsureIndexesSafeAsync("cdn_file_tokens",
        [
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("ReuploadedAt"),
                new CreateIndexOptions { Name = "idx_cdn_file_tokens_ttl", ExpireAfter = TimeSpan.FromDays(7) })
        ], cancellationToken);
    }

    internal async Task SeedDefaultManifestEntriesAsync(CancellationToken cancellationToken = default)
    {
        var collection = database.GetCollection<BsonDocument>(ManifestMetadataCollection);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var defaultEntries = new (string Id, string Kind, int SchemaVersion)[]
        {
            ("builtin:calls-indexes", "indexes", 1),
            ("builtin:cdn-tokens", "indexes", 1),
            ("builtin:group-call-stars", "schema", 1)
        };

        foreach (var (id, kind, schemaVersion) in defaultEntries)
        {
            var update = Builders<BsonDocument>.Update
                .SetOnInsert("_id", id)
                .SetOnInsert("Kind", kind)
                .SetOnInsert("SchemaVersion", schemaVersion)
                .SetOnInsert("SeededAt", now);

            await collection.UpdateOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", id),
                update,
                new UpdateOptions { IsUpsert = true },
                cancellationToken);
        }
    }

    internal async Task<int> SeedManifestFileAsync(string manifestPath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(manifestPath))
        {
            logger.LogWarning("Content manifest file not found at {Path}; skipping manifest upsert.", manifestPath);
            return 0;
        }

        var json = await File.ReadAllTextAsync(manifestPath, cancellationToken);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("collections", out var collectionsEl) ||
            collectionsEl.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }

        var upserted = 0;
        foreach (var collectionProp in collectionsEl.EnumerateObject())
        {
            var collectionName = collectionProp.Name;
            // Strict safety guard: never write directly to EventFlow read-model or event-store collections.
            if (string.IsNullOrWhiteSpace(collectionName) ||
                collectionName.StartsWith("eventflow-", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("Skipping protected collection {Collection} in content manifest.", collectionName);
                continue;
            }

            if (collectionProp.Value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var collection = database.GetCollection<BsonDocument>(collectionName);
            foreach (var itemEl in collectionProp.Value.EnumerateArray())
            {
                if (itemEl.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var bson = BsonDocument.Parse(itemEl.GetRawText());
                if (!bson.TryGetValue("_id", out var idValue) || idValue.IsBsonNull)
                {
                    continue;
                }

                var updates = new List<UpdateDefinition<BsonDocument>>();
                foreach (var element in bson.Elements)
                {
                    updates.Add(Builders<BsonDocument>.Update.SetOnInsert(element.Name, element.Value));
                }

                if (updates.Count == 0)
                {
                    continue;
                }

                var result = await collection.UpdateOneAsync(
                    Builders<BsonDocument>.Filter.Eq("_id", idValue),
                    Builders<BsonDocument>.Update.Combine(updates),
                    new UpdateOptions { IsUpsert = true },
                    cancellationToken);

                if (result.UpsertedId != null)
                {
                    upserted++;
                }
            }
        }

        return upserted;
    }

    private async Task EnsureIndexesSafeAsync(
        string collectionName,
        IEnumerable<CreateIndexModel<BsonDocument>> models,
        CancellationToken cancellationToken)
    {
        try
        {
            var collection = database.GetCollection<BsonDocument>(collectionName);
            await collection.Indexes.CreateManyAsync(models, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Index initialization skipped or already present on {Collection}", collectionName);
        }
    }
}
