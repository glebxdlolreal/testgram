using System.Security.Cryptography;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Auth;

public sealed class WebAuthorizationDocument
{
    [BsonId]
    public string Id { get; set; } = null!; // "{UserId}:{Hash}"

    public long UserId { get; set; }
    public long Hash { get; set; }
    public long BotId { get; set; }
    public string Domain { get; set; } = string.Empty;
    public string Browser { get; set; } = string.Empty;
    public string Platform { get; set; } = string.Empty;
    public int DateCreated { get; set; }
    public int DateActive { get; set; }
    public string Ip { get; set; } = string.Empty;
    public string Region { get; set; } = string.Empty;
}

/// <summary>
/// Persists Telegram Login Widget / OAuth web authorizations in MongoDB <c>web_authorizations</c>,
/// decoupled from MTProto <c>DeviceReadModel</c> sessions.
/// </summary>
public interface IWebAuthorizationStore
{
    Task<WebAuthorizationDocument> RecordAsync(
        long userId,
        long botId,
        string domain,
        string? browser = null,
        string? platform = null,
        string? ip = null,
        string? region = null,
        CancellationToken cancellationToken = default);

    Task<List<WebAuthorizationDocument>> GetByUserIdAsync(long userId, CancellationToken cancellationToken = default);
    Task<bool> DeleteByHashAsync(long userId, long hash, CancellationToken cancellationToken = default);
    Task<long> DeleteAllByUserIdAsync(long userId, CancellationToken cancellationToken = default);
}

public sealed class WebAuthorizationStore(IMongoDatabase database)
    : IWebAuthorizationStore, ISingletonDependency
{
    public const string CollectionName = "web_authorizations";

    private IMongoCollection<WebAuthorizationDocument> Collection =>
        database.GetCollection<WebAuthorizationDocument>(CollectionName);

    public async Task<WebAuthorizationDocument> RecordAsync(
        long userId,
        long botId,
        string domain,
        string? browser = null,
        string? platform = null,
        string? ip = null,
        string? region = null,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow.ToTimestamp();
        var normalizedDomain = domain?.Trim() ?? string.Empty;

        // Reuse existing entry for the same (user, bot, domain) if present; otherwise create one with a CSPRNG hash.
        var existing = await Collection
            .Find(p => p.UserId == userId && p.BotId == botId && p.Domain == normalizedDomain)
            .FirstOrDefaultAsync(cancellationToken);

        if (existing != null)
        {
            existing.DateActive = now;
            if (!string.IsNullOrWhiteSpace(browser)) existing.Browser = browser;
            if (!string.IsNullOrWhiteSpace(platform)) existing.Platform = platform;
            if (!string.IsNullOrWhiteSpace(ip)) existing.Ip = ip;
            if (!string.IsNullOrWhiteSpace(region)) existing.Region = region;

            await Collection.ReplaceOneAsync(p => p.Id == existing.Id, existing, cancellationToken: cancellationToken);
            return existing;
        }

        long hash;
        do
        {
            hash = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8));
        } while (hash == 0);

        var doc = new WebAuthorizationDocument
        {
            Id = $"{userId}:{hash}",
            UserId = userId,
            Hash = hash,
            BotId = botId,
            Domain = normalizedDomain,
            Browser = browser ?? string.Empty,
            Platform = platform ?? string.Empty,
            DateCreated = now,
            DateActive = now,
            Ip = ip ?? string.Empty,
            Region = region ?? string.Empty
        };

        await Collection.InsertOneAsync(doc, cancellationToken: cancellationToken);
        return doc;
    }

    public async Task<List<WebAuthorizationDocument>> GetByUserIdAsync(long userId, CancellationToken cancellationToken = default)
    {
        return await Collection
            .Find(p => p.UserId == userId)
            .SortByDescending(p => p.DateActive)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> DeleteByHashAsync(long userId, long hash, CancellationToken cancellationToken = default)
    {
        var result = await Collection.DeleteOneAsync(
            p => p.UserId == userId && p.Hash == hash,
            cancellationToken);
        return result.DeletedCount > 0;
    }

    public async Task<long> DeleteAllByUserIdAsync(long userId, CancellationToken cancellationToken = default)
    {
        var result = await Collection.DeleteManyAsync(p => p.UserId == userId, cancellationToken);
        return result.DeletedCount;
    }
}
