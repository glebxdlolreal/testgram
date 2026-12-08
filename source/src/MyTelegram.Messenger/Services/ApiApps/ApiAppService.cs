using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.ApiApps;

namespace MyTelegram.Messenger.Services.ApiApps;

/// <summary>
/// MongoDB-backed <c>api_apps</c> store with in-memory TTL caching and cross-process invalidation.
/// </summary>
public sealed class ApiAppService(
    IMongoDatabase database,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    ILogger<ApiAppService> logger) : IApiAppService
{
    private static readonly TimeSpan PositiveCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<int, CacheEntry> _cache = new();

    private IMongoCollection<BsonDocument> Collection =>
        database.GetCollection<BsonDocument>(ApiAppConsts.CollectionName);

    public bool TryGetCached(int apiId, out ApiAppSummary? app)
    {
        if (apiId > 0 && _cache.TryGetValue(apiId, out var entry) && entry.ExpiresAtUtc > DateTime.UtcNow)
        {
            app = entry.App;
            return entry.App != null;
        }

        app = null;
        return false;
    }

    public async Task<ApiAppSummary?> GetByApiIdAsync(int apiId, CancellationToken cancellationToken = default)
    {
        if (apiId <= 0)
        {
            return null;
        }

        var now = DateTime.UtcNow;
        if (_cache.TryGetValue(apiId, out var cached) && cached.ExpiresAtUtc > now)
        {
            return cached.App;
        }

        var doc = await Collection
            .Find(Builders<BsonDocument>.Filter.Eq("ApiId", apiId))
            .FirstOrDefaultAsync(cancellationToken);

        var summary = doc == null ? null : MapSummary(doc);
        _cache[apiId] = new CacheEntry(summary, now + (summary != null ? PositiveCacheTtl : NegativeCacheTtl));
        return summary;
    }

    public void Invalidate(int apiId)
    {
        if (apiId <= 0)
        {
            _cache.Clear();
            return;
        }

        _cache.TryRemove(apiId, out _);
    }

    public async Task WarmUpAsync(CancellationToken cancellationToken = default)
    {
        var docs = await Collection.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync(cancellationToken);
        var expires = DateTime.UtcNow + PositiveCacheTtl;
        foreach (var doc in docs)
        {
            var summary = MapSummary(doc);
            if (summary != null)
            {
                _cache[summary.ApiId] = new CacheEntry(summary, expires);
            }
        }

        logger.LogInformation("Loaded {Count} API applications into cache", docs.Count);
    }

    public async Task EnsureInitializedAndSeededAsync(CancellationToken cancellationToken = default)
    {
        await EnsureIndexesAndCounterAsync(database, cancellationToken);

        var seeds = new List<OfficialApiAppSeed>(OfficialApiAppsCatalog.DefaultApps);
        var extras = options.CurrentValue.ApiApps?.ExtraOfficialApps;
        if (extras != null)
        {
            foreach (var extra in extras)
            {
                if (extra.ApiId > 0 && !string.IsNullOrWhiteSpace(extra.ApiHash))
                {
                    seeds.Add(new OfficialApiAppSeed(
                        extra.ApiId,
                        extra.ApiHash.Trim(),
                        string.IsNullOrWhiteSpace(extra.Title) ? $"App {extra.ApiId}" : extra.Title.Trim(),
                        string.IsNullOrWhiteSpace(extra.ShortName) ? $"app {extra.ApiId}" : extra.ShortName.Trim(),
                        ApiAppValidator.NormalizePlatform(extra.Platform),
                        extra.CanSignUp,
                        extra.IsPublishedFlood));
                }
            }
        }

        await SeedOfficialAppsAsync(database, seeds, cancellationToken);
        await WarmUpAsync(cancellationToken);
    }

    public async Task<ApiAppSummary?> ValidateAuthAppAsync(
        int apiId,
        string? apiHash,
        bool requireSignUpPermission = false,
        bool checkPublishedFlood = true,
        CancellationToken cancellationToken = default)
    {
        if (apiId <= 0 || string.IsNullOrWhiteSpace(apiHash))
        {
            RpcErrors.RpcErrors400.ApiIdInvalid.ThrowRpcError();
        }

        var cfg = options.CurrentValue.ApiApps ?? new ApiAppsConfig();
        if (!cfg.StrictValidation)
        {
            return await GetByApiIdAsync(apiId, cancellationToken);
        }

        var app = await GetByApiIdAsync(apiId, cancellationToken);
        if (app == null || app.IsRevoked || !FixedTimeEquals(app.ApiHash, apiHash!))
        {
            logger.LogWarning("Rejected auth request with invalid api_id={ApiId}", apiId);
            RpcErrors.RpcErrors400.ApiIdInvalid.ThrowRpcError();
        }

        if (checkPublishedFlood && app!.IsPublishedFlood)
        {
            logger.LogWarning("Rejected auth request with published-flood api_id={ApiId}", apiId);
            RpcErrors.RpcErrors400.ApiIdPublishedFlood.ThrowRpcError();
        }

        if (requireSignUpPermission && !app!.CanSignUp && !cfg.AllowUnofficialSignUp)
        {
            logger.LogInformation("Rejected sign-up via unofficial api_id={ApiId} ({Title})", apiId, app.Title);
            RpcErrors.RpcErrors400.PhoneNumberAppSignupForbidden.ThrowRpcError();
        }

        return app;
    }

    public async Task<ApiAppSummary?> ValidateConnectionApiIdAsync(
        int apiId,
        CancellationToken cancellationToken = default)
    {
        if (apiId <= 0)
        {
            RpcErrors.RpcErrors400.ConnectionApiIdInvalid.ThrowRpcError();
        }

        var cfg = options.CurrentValue.ApiApps ?? new ApiAppsConfig();
        if (!cfg.StrictValidation)
        {
            return await GetByApiIdAsync(apiId, cancellationToken);
        }

        var app = await GetByApiIdAsync(apiId, cancellationToken);
        if (app == null || app.IsRevoked)
        {
            logger.LogWarning("Rejected initConnection with unknown/revoked api_id={ApiId}", apiId);
            RpcErrors.RpcErrors400.ConnectionApiIdInvalid.ThrowRpcError();
        }

        return app;
    }

    public static async Task EnsureIndexesAndCounterAsync(IMongoDatabase database, CancellationToken cancellationToken = default)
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
        ], cancellationToken);

        var counters = database.GetCollection<BsonDocument>("counters");
        var counterFilter = Builders<BsonDocument>.Filter.Eq("_id", ApiAppConsts.CounterId);
        var counterUpdate = Builders<BsonDocument>.Update.SetOnInsert("seq", ApiAppConsts.InitialAllocatedApiId);
        await counters.UpdateOneAsync(counterFilter, counterUpdate, new UpdateOptions { IsUpsert = true }, cancellationToken);
    }

    public static async Task SeedOfficialAppsAsync(
        IMongoDatabase database,
        IEnumerable<OfficialApiAppSeed> seeds,
        CancellationToken cancellationToken = default)
    {
        var collection = database.GetCollection<BsonDocument>(ApiAppConsts.CollectionName);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        foreach (var seed in seeds)
        {
            var filter = Builders<BsonDocument>.Filter.Eq("ApiId", seed.ApiId);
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

            await collection.UpdateOneAsync(filter, update, new UpdateOptions { IsUpsert = true }, cancellationToken);
        }
    }

    private static bool FixedTimeEquals(string expected, string actual)
    {
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(actual);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static ApiAppSummary? MapSummary(BsonDocument doc)
    {
        if (!doc.TryGetValue("ApiId", out var apiIdVal) || !apiIdVal.IsNumeric)
        {
            return null;
        }

        return new ApiAppSummary(
            ApiId: apiIdVal.ToInt32(),
            ApiHash: doc.GetValue("ApiHash", string.Empty).AsString,
            OwnerUserId: doc.TryGetValue("OwnerUserId", out var ownerVal) && ownerVal.IsNumeric ? ownerVal.ToInt64() : 0L,
            Title: doc.GetValue("Title", string.Empty).AsString,
            ShortName: doc.GetValue("ShortName", string.Empty).AsString,
            Platform: doc.GetValue("Platform", string.Empty).AsString,
            IsOfficial: doc.TryGetValue("IsOfficial", out var offVal) && offVal.IsBoolean && offVal.AsBoolean,
            CanSignUp: doc.TryGetValue("CanSignUp", out var suVal) && suVal.IsBoolean && suVal.AsBoolean,
            IsPublishedFlood: doc.TryGetValue("IsPublishedFlood", out var pfVal) && pfVal.IsBoolean && pfVal.AsBoolean,
            IsRevoked: doc.TryGetValue("IsRevoked", out var revVal) && revVal.IsBoolean && revVal.AsBoolean);
    }

    private sealed record CacheEntry(ApiAppSummary? App, DateTime ExpiresAtUtc);
}
