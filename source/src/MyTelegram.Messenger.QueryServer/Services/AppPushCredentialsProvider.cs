using System.Collections.Concurrent;
using EventFlow.Queries;
using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.ApiApps;
using MyTelegram.Queries;

namespace MyTelegram.Messenger.QueryServer.Services;

public sealed record AppWnsCredentials(string PackageSid, string ClientSecret);

public sealed record AppPushCredentials(string? FcmServiceAccountJson, AppWnsCredentials? Wns);

/// <summary>
/// Resolves per-application push credentials (<c>FcmCredentials</c> / <c>WnsCredentials</c>) stored
/// in MongoDB <c>api_apps</c> by MyPortal for the <c>ApiId</c> of a device's permanent auth key.
/// </summary>
public interface IAppPushCredentialsProvider
{
    Task<AppPushCredentials?> GetForDeviceAsync(long permAuthKeyId, CancellationToken cancellationToken = default);
    void Invalidate(int apiId);
}

public sealed class AppPushCredentialsProvider : IAppPushCredentialsProvider, ISingletonDependency
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    private readonly IMongoDatabase _database;
    private readonly IQueryProcessor _queryProcessor;
    private readonly ILogger<AppPushCredentialsProvider> _logger;
    private readonly byte[] _decryptionKey;

    private readonly ConcurrentDictionary<long, (int ApiId, DateTime ExpiresAtUtc)> _deviceApiIdCache = new();
    private readonly ConcurrentDictionary<int, (AppPushCredentials? Creds, DateTime ExpiresAtUtc)> _appCredsCache = new();

    public AppPushCredentialsProvider(
        IMongoDatabase database,
        IQueryProcessor queryProcessor,
        IConfiguration configuration,
        ILogger<AppPushCredentialsProvider> logger)
    {
        _database = database;
        _queryProcessor = queryProcessor;
        _logger = logger;

        var encryptionKeyBase64 = configuration["Portal:EncryptionKeyBase64"];
        var accessHashSecretKey = configuration["App:AccessHashSecretKey"];
        _decryptionKey = ApiAppSecretCrypto.DeriveKey(
            encryptionKeyBase64,
            accessHashSecretKey,
            out _,
            out _);
    }

    public void Invalidate(int apiId)
    {
        if (apiId <= 0)
        {
            _appCredsCache.Clear();
            return;
        }

        _appCredsCache.TryRemove(apiId, out _);
    }

    public async Task<AppPushCredentials?> GetForDeviceAsync(long permAuthKeyId, CancellationToken cancellationToken = default)
    {
        if (permAuthKeyId == 0)
        {
            return null;
        }

        var apiId = await ResolveApiIdAsync(permAuthKeyId, cancellationToken);
        if (apiId <= 0)
        {
            return null;
        }

        return await GetByApiIdAsync(apiId, cancellationToken);
    }

    private async Task<int> ResolveApiIdAsync(long permAuthKeyId, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        if (_deviceApiIdCache.TryGetValue(permAuthKeyId, out var cached) && cached.ExpiresAtUtc > now)
        {
            return cached.ApiId;
        }

        try
        {
            var device = await _queryProcessor.ProcessAsync(new GetDeviceByAuthKeyIdQuery(permAuthKeyId), cancellationToken);
            var apiId = device?.ApiId ?? 0;
            _deviceApiIdCache[permAuthKeyId] = (apiId, now + CacheTtl);
            return apiId;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not resolve ApiId for permAuthKeyId={PermAuthKeyId}", permAuthKeyId);
            return 0;
        }
    }

    private async Task<AppPushCredentials?> GetByApiIdAsync(int apiId, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        if (_appCredsCache.TryGetValue(apiId, out var cached) && cached.ExpiresAtUtc > now)
        {
            return cached.Creds;
        }

        try
        {
            var collection = _database.GetCollection<BsonDocument>(ApiAppConsts.CollectionName);
            var doc = await collection
                .Find(Builders<BsonDocument>.Filter.Eq("ApiId", apiId))
                .FirstOrDefaultAsync(cancellationToken);

            var creds = doc == null ? null : ParseCredentials(doc, apiId);
            _appCredsCache[apiId] = (creds, now + CacheTtl);
            return creds;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read per-app push credentials from api_apps for apiId={ApiId}", apiId);
            return null;
        }
    }

    internal AppPushCredentials? ParseCredentials(BsonDocument doc, int apiId)
    {
        string? fcmJson = null;
        if (doc.TryGetValue("FcmCredentials", out var fcmVal) && fcmVal.IsBsonDocument)
        {
            var f = fcmVal.AsBsonDocument;
            if (f.TryGetValue("EncryptedServiceAccountJson", out var enc) && enc.IsString && !string.IsNullOrWhiteSpace(enc.AsString))
            {
                try
                {
                    fcmJson = ApiAppSecretCrypto.Decrypt(_decryptionKey, enc.AsString);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to decrypt per-app FcmCredentials for apiId={ApiId}", apiId);
                }
            }
        }

        AppWnsCredentials? wns = null;
        if (doc.TryGetValue("WnsCredentials", out var wnsVal) && wnsVal.IsBsonDocument)
        {
            var w = wnsVal.AsBsonDocument;
            var sid = w.TryGetValue("PackageSid", out var sidVal) && sidVal.IsString ? sidVal.AsString : string.Empty;
            if (!string.IsNullOrWhiteSpace(sid)
                && w.TryGetValue("EncryptedClientSecret", out var enc)
                && enc.IsString
                && !string.IsNullOrWhiteSpace(enc.AsString))
            {
                try
                {
                    var secret = ApiAppSecretCrypto.Decrypt(_decryptionKey, enc.AsString);
                    if (!string.IsNullOrWhiteSpace(secret))
                    {
                        wns = new AppWnsCredentials(sid.Trim(), secret.Trim());
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to decrypt per-app WnsCredentials for apiId={ApiId}", apiId);
                }
            }
        }

        if (fcmJson == null && wns == null)
        {
            return null;
        }

        return new AppPushCredentials(fcmJson, wns);
    }
}
