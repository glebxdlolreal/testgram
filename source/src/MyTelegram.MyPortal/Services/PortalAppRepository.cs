using System.Security.Cryptography;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.ApiApps;
using MyTelegram.Core;
using MyTelegram.EventBus;

namespace MyTelegram.MyPortal.Services;

public sealed record PortalAppRecord(
    int ApiId,
    string ApiHash,
    long OwnerUserId,
    string Title,
    string ShortName,
    string Url,
    string Platform,
    string Description,
    long CreatedAt,
    long UpdatedAt,
    PortalFcmMeta? Fcm,
    PortalWnsMeta? Wns);

public sealed record PortalFcmMeta(string Name, string Project, string Email);
public sealed record PortalWnsMeta(string Sid);

public sealed record AppMutationResult(bool Ok, PortalAppRecord? App, int StatusCode, string? ErrorText, string? ErrorField);

public interface IPortalAppRepository
{
    Task EnsureIndexesAsync(CancellationToken cancellationToken = default);
    Task<PortalAppRecord?> GetByOwnerUserIdAsync(long ownerUserId, CancellationToken cancellationToken = default);
    Task<AppMutationResult> CreateAsync(long ownerUserId, string? title, string? shortName, string? url, string? platform, string? description, CancellationToken cancellationToken = default);
    Task<AppMutationResult> UpdateAsync(long ownerUserId, string? title, string? shortName, CancellationToken cancellationToken = default);
    Task<AppMutationResult> SaveFcmAsync(long ownerUserId, string fileName, string jsonContent, CancellationToken cancellationToken = default);
    Task<AppMutationResult> DeleteFcmAsync(long ownerUserId, CancellationToken cancellationToken = default);
    Task<AppMutationResult> SaveWnsAsync(long ownerUserId, string? packageSid, string? clientSecret, CancellationToken cancellationToken = default);
    Task<AppMutationResult> DeleteWnsAsync(long ownerUserId, CancellationToken cancellationToken = default);
}

public sealed class PortalAppRepository(
    IMongoDatabase database,
    IEventBus eventBus,
    SecretProtector secretProtector,
    ILogger<PortalAppRepository> logger) : IPortalAppRepository
{
    private IMongoCollection<BsonDocument> Collection =>
        database.GetCollection<BsonDocument>(ApiAppConsts.CollectionName);

    public async Task EnsureIndexesAsync(CancellationToken cancellationToken = default)
    {
        await Collection.Indexes.CreateManyAsync(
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
        await counters.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", ApiAppConsts.CounterId),
            Builders<BsonDocument>.Update.SetOnInsert("seq", ApiAppConsts.InitialAllocatedApiId),
            new UpdateOptions { IsUpsert = true },
            cancellationToken);
    }

    public async Task<PortalAppRecord?> GetByOwnerUserIdAsync(long ownerUserId, CancellationToken cancellationToken = default)
    {
        if (ownerUserId <= 0)
        {
            return null;
        }

        var doc = await Collection
            .Find(Builders<BsonDocument>.Filter.Eq("OwnerUserId", ownerUserId))
            .FirstOrDefaultAsync(cancellationToken);

        return doc == null ? null : MapRecord(doc);
    }

    public async Task<AppMutationResult> CreateAsync(
        long ownerUserId,
        string? title,
        string? shortName,
        string? url,
        string? platform,
        string? description,
        CancellationToken cancellationToken = default)
    {
        var titleErr = ApiAppValidator.ValidateTitle(title);
        if (titleErr != null)
        {
            return new AppMutationResult(false, null, StatusCodes.Status400BadRequest, titleErr, "app_title");
        }

        var shortErr = ApiAppValidator.ValidateShortName(shortName);
        if (shortErr != null)
        {
            return new AppMutationResult(false, null, StatusCodes.Status400BadRequest, shortErr, "app_shortname");
        }

        var urlErr = ApiAppValidator.ValidateUrl(url);
        if (urlErr != null)
        {
            return new AppMutationResult(false, null, StatusCodes.Status400BadRequest, urlErr, "app_url");
        }

        var descErr = ApiAppValidator.ValidateDescription(description);
        if (descErr != null)
        {
            return new AppMutationResult(false, null, StatusCodes.Status400BadRequest, descErr, "app_desc");
        }

        var existing = await GetByOwnerUserIdAsync(ownerUserId, cancellationToken);
        if (existing != null)
        {
            return new AppMutationResult(false, existing, StatusCodes.Status400BadRequest, "You already have an application registered on this account.", null);
        }

        var cleanTitle = title!.Trim();
        var cleanShort = shortName!.Trim();
        var normShort = ApiAppValidator.NormalizeShortName(cleanShort);
        var cleanUrl = (url ?? string.Empty).Trim();
        if (string.Equals(cleanUrl, "https://", StringComparison.OrdinalIgnoreCase))
        {
            cleanUrl = string.Empty;
        }

        var cleanPlatform = ApiAppValidator.NormalizePlatform(platform);
        var cleanDesc = (description ?? string.Empty).Trim();

        var shortConflict = await Collection
            .Find(Builders<BsonDocument>.Filter.Eq("ShortNameNormalized", normShort))
            .AnyAsync(cancellationToken);
        if (shortConflict)
        {
            return new AppMutationResult(false, null, StatusCodes.Status400BadRequest, "This short name is already taken.", "app_shortname");
        }

        var apiId = await AllocateApiIdAsync(cancellationToken);
        var apiHash = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var doc = new BsonDocument
        {
            ["_id"] = $"app-{apiId}",
            ["ApiId"] = apiId,
            ["ApiHash"] = apiHash,
            ["OwnerUserId"] = ownerUserId,
            ["Title"] = cleanTitle,
            ["ShortName"] = cleanShort,
            ["ShortNameNormalized"] = normShort,
            ["Url"] = cleanUrl,
            ["Platform"] = cleanPlatform,
            ["Description"] = cleanDesc,
            ["IsOfficial"] = false,
            ["CanSignUp"] = false,
            ["IsPublishedFlood"] = false,
            ["IsRevoked"] = false,
            ["CreatedAt"] = now,
            ["UpdatedAt"] = now
        };

        try
        {
            await Collection.InsertOneAsync(doc, cancellationToken: cancellationToken);
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            var msg = ex.WriteError.Message ?? string.Empty;
            if (msg.Contains("shortname", StringComparison.OrdinalIgnoreCase))
            {
                return new AppMutationResult(false, null, StatusCodes.Status400BadRequest, "This short name is already taken.", "app_shortname");
            }

            return new AppMutationResult(false, null, StatusCodes.Status400BadRequest, "An application already exists for this account.", null);
        }

        await eventBus.PublishAsync(new ApiAppCacheInvalidatedEvent(apiId));
        logger.LogInformation("Created API app api_id={ApiId} shortname={ShortName} for user {UserId}", apiId, cleanShort, ownerUserId);
        return new AppMutationResult(true, MapRecord(doc), StatusCodes.Status200OK, null, null);
    }

    public async Task<AppMutationResult> UpdateAsync(
        long ownerUserId,
        string? title,
        string? shortName,
        CancellationToken cancellationToken = default)
    {
        var existing = await GetByOwnerUserIdAsync(ownerUserId, cancellationToken);
        if (existing == null)
        {
            return new AppMutationResult(false, null, StatusCodes.Status404NotFound, "Application not found.", null);
        }

        var titleErr = ApiAppValidator.ValidateTitle(title);
        if (titleErr != null)
        {
            return new AppMutationResult(false, null, StatusCodes.Status400BadRequest, titleErr, "app_title");
        }

        var shortErr = ApiAppValidator.ValidateShortName(shortName);
        if (shortErr != null)
        {
            return new AppMutationResult(false, null, StatusCodes.Status400BadRequest, shortErr, "app_shortname");
        }

        var cleanTitle = title!.Trim();
        var cleanShort = shortName!.Trim();
        var normShort = ApiAppValidator.NormalizeShortName(cleanShort);

        var conflictFilter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("ShortNameNormalized", normShort),
            Builders<BsonDocument>.Filter.Ne("ApiId", existing.ApiId));

        if (await Collection.Find(conflictFilter).AnyAsync(cancellationToken))
        {
            return new AppMutationResult(false, null, StatusCodes.Status400BadRequest, "This short name is already taken.", "app_shortname");
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var update = Builders<BsonDocument>.Update
            .Set("Title", cleanTitle)
            .Set("ShortName", cleanShort)
            .Set("ShortNameNormalized", normShort)
            .Set("UpdatedAt", now);

        try
        {
            await Collection.UpdateOneAsync(
                Builders<BsonDocument>.Filter.Eq("ApiId", existing.ApiId),
                update,
                cancellationToken: cancellationToken);
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            return new AppMutationResult(false, null, StatusCodes.Status400BadRequest, "This short name is already taken.", "app_shortname");
        }

        await eventBus.PublishAsync(new ApiAppCacheInvalidatedEvent(existing.ApiId));
        var updated = await GetByOwnerUserIdAsync(ownerUserId, cancellationToken);
        return new AppMutationResult(true, updated, StatusCodes.Status200OK, null, null);
    }

    public async Task<AppMutationResult> SaveFcmAsync(
        long ownerUserId,
        string fileName,
        string jsonContent,
        CancellationToken cancellationToken = default)
    {
        var existing = await GetByOwnerUserIdAsync(ownerUserId, cancellationToken);
        if (existing == null)
        {
            return new AppMutationResult(false, null, StatusCodes.Status404NotFound, "Application not found.", null);
        }

        if (string.IsNullOrWhiteSpace(jsonContent) || jsonContent.Length > 64 * 1024)
        {
            return new AppMutationResult(false, null, StatusCodes.Status400BadRequest, "Invalid service json file.", null);
        }

        string projectId;
        string clientEmail;
        try
        {
            using var parsed = JsonDocument.Parse(jsonContent);
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new AppMutationResult(false, null, StatusCodes.Status400BadRequest, "Invalid service json file.", null);
            }

            var type = root.TryGetProperty("type", out var tProp) && tProp.ValueKind == JsonValueKind.String ? tProp.GetString() : null;
            projectId = root.TryGetProperty("project_id", out var pProp) && pProp.ValueKind == JsonValueKind.String ? pProp.GetString() ?? string.Empty : string.Empty;
            clientEmail = root.TryGetProperty("client_email", out var eProp) && eProp.ValueKind == JsonValueKind.String ? eProp.GetString() ?? string.Empty : string.Empty;
            var privateKey = root.TryGetProperty("private_key", out var kProp) && kProp.ValueKind == JsonValueKind.String ? kProp.GetString() : null;

            if (!string.Equals(type, "service_account", StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(projectId) ||
                string.IsNullOrWhiteSpace(clientEmail) ||
                string.IsNullOrWhiteSpace(privateKey))
            {
                return new AppMutationResult(false, null, StatusCodes.Status400BadRequest, "Invalid service json file.", null);
            }
        }
        catch (JsonException)
        {
            return new AppMutationResult(false, null, StatusCodes.Status400BadRequest, "Invalid service json file.", null);
        }

        var safeFileName = Path.GetFileName(string.IsNullOrWhiteSpace(fileName) ? "service-account.json" : fileName);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var fcmDoc = new BsonDocument
        {
            ["FileName"] = safeFileName,
            ["ProjectId"] = projectId.Trim(),
            ["ClientEmail"] = clientEmail.Trim(),
            ["EncryptedServiceAccountJson"] = secretProtector.Encrypt(jsonContent),
            ["UpdatedAt"] = now
        };

        await Collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("ApiId", existing.ApiId),
            Builders<BsonDocument>.Update.Set("FcmCredentials", fcmDoc).Set("UpdatedAt", now),
            cancellationToken: cancellationToken);

        var updated = await GetByOwnerUserIdAsync(ownerUserId, cancellationToken);
        return new AppMutationResult(true, updated, StatusCodes.Status200OK, null, null);
    }

    public async Task<AppMutationResult> DeleteFcmAsync(long ownerUserId, CancellationToken cancellationToken = default)
    {
        var existing = await GetByOwnerUserIdAsync(ownerUserId, cancellationToken);
        if (existing == null)
        {
            return new AppMutationResult(false, null, StatusCodes.Status404NotFound, "Application not found.", null);
        }

        await Collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("ApiId", existing.ApiId),
            Builders<BsonDocument>.Update
                .Unset("FcmCredentials")
                .Set("UpdatedAt", DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
            cancellationToken: cancellationToken);

        return new AppMutationResult(true, await GetByOwnerUserIdAsync(ownerUserId, cancellationToken), StatusCodes.Status200OK, null, null);
    }

    public async Task<AppMutationResult> SaveWnsAsync(
        long ownerUserId,
        string? packageSid,
        string? clientSecret,
        CancellationToken cancellationToken = default)
    {
        var existing = await GetByOwnerUserIdAsync(ownerUserId, cancellationToken);
        if (existing == null)
        {
            return new AppMutationResult(false, null, StatusCodes.Status404NotFound, "Application not found.", null);
        }

        var sidErr = ApiAppValidator.ValidateWnsPackageSid(packageSid);
        if (sidErr != null)
        {
            return new AppMutationResult(false, null, StatusCodes.Status400BadRequest, sidErr, "wns_package_sid");
        }

        var secErr = ApiAppValidator.ValidateWnsClientSecret(clientSecret);
        if (secErr != null)
        {
            return new AppMutationResult(false, null, StatusCodes.Status400BadRequest, secErr, "wns_client_secret");
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var wnsDoc = new BsonDocument
        {
            ["PackageSid"] = packageSid!.Trim(),
            ["EncryptedClientSecret"] = secretProtector.Encrypt(clientSecret!.Trim()),
            ["UpdatedAt"] = now
        };

        await Collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("ApiId", existing.ApiId),
            Builders<BsonDocument>.Update.Set("WnsCredentials", wnsDoc).Set("UpdatedAt", now),
            cancellationToken: cancellationToken);

        return new AppMutationResult(true, await GetByOwnerUserIdAsync(ownerUserId, cancellationToken), StatusCodes.Status200OK, null, null);
    }

    public async Task<AppMutationResult> DeleteWnsAsync(long ownerUserId, CancellationToken cancellationToken = default)
    {
        var existing = await GetByOwnerUserIdAsync(ownerUserId, cancellationToken);
        if (existing == null)
        {
            return new AppMutationResult(false, null, StatusCodes.Status404NotFound, "Application not found.", null);
        }

        await Collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("ApiId", existing.ApiId),
            Builders<BsonDocument>.Update
                .Unset("WnsCredentials")
                .Set("UpdatedAt", DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
            cancellationToken: cancellationToken);

        return new AppMutationResult(true, await GetByOwnerUserIdAsync(ownerUserId, cancellationToken), StatusCodes.Status200OK, null, null);
    }

    private async Task<int> AllocateApiIdAsync(CancellationToken cancellationToken)
    {
        var counters = database.GetCollection<BsonDocument>("counters");
        var result = await counters.FindOneAndUpdateAsync(
            Builders<BsonDocument>.Filter.Eq("_id", ApiAppConsts.CounterId),
            Builders<BsonDocument>.Update.Inc("seq", 1L),
            new FindOneAndUpdateOptions<BsonDocument>
            {
                IsUpsert = true,
                ReturnDocument = ReturnDocument.After
            },
            cancellationToken);

        var seq = result["seq"].ToInt64();
        if (seq < ApiAppConsts.InitialAllocatedApiId)
        {
            result = await counters.FindOneAndUpdateAsync(
                Builders<BsonDocument>.Filter.Eq("_id", ApiAppConsts.CounterId),
                Builders<BsonDocument>.Update.Max("seq", ApiAppConsts.InitialAllocatedApiId + 1),
                new FindOneAndUpdateOptions<BsonDocument>
                {
                    ReturnDocument = ReturnDocument.After
                },
                cancellationToken);
            seq = result["seq"].ToInt64();
        }

        return checked((int)seq);
    }

    private static PortalAppRecord MapRecord(BsonDocument doc)
    {
        PortalFcmMeta? fcm = null;
        if (doc.TryGetValue("FcmCredentials", out var fcmVal) && fcmVal.IsBsonDocument)
        {
            var f = fcmVal.AsBsonDocument;
            fcm = new PortalFcmMeta(
                f.GetValue("FileName", string.Empty).AsString,
                f.GetValue("ProjectId", string.Empty).AsString,
                f.GetValue("ClientEmail", string.Empty).AsString);
        }

        PortalWnsMeta? wns = null;
        if (doc.TryGetValue("WnsCredentials", out var wnsVal) && wnsVal.IsBsonDocument)
        {
            var w = wnsVal.AsBsonDocument;
            wns = new PortalWnsMeta(w.GetValue("PackageSid", string.Empty).AsString);
        }

        return new PortalAppRecord(
            ApiId: doc["ApiId"].ToInt32(),
            ApiHash: doc["ApiHash"].AsString,
            OwnerUserId: doc.TryGetValue("OwnerUserId", out var o) && o.IsNumeric ? o.ToInt64() : 0L,
            Title: doc.GetValue("Title", string.Empty).AsString,
            ShortName: doc.GetValue("ShortName", string.Empty).AsString,
            Url: doc.GetValue("Url", string.Empty).AsString,
            Platform: doc.GetValue("Platform", "other").AsString,
            Description: doc.GetValue("Description", string.Empty).AsString,
            CreatedAt: doc.TryGetValue("CreatedAt", out var c) && c.IsNumeric ? c.ToInt64() : 0L,
            UpdatedAt: doc.TryGetValue("UpdatedAt", out var u) && u.IsNumeric ? u.ToInt64() : 0L,
            Fcm: fcm,
            Wns: wns);
    }
}
