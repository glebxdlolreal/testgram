using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>
/// Server-side Telegram Mini App CloudStorage backing <c>bots.invokeWebViewCustomMethod</c>
/// (<c>saveStorageValue</c>, <c>getStorageValues</c>, <c>deleteStorageValues</c>,
/// <c>getStorageKeys</c>).
/// See https://corefork.telegram.org/bots/webapps#cloudstorage
/// </summary>
public interface IBotCloudStorageService
{
    Task SaveValueAsync(long botId, long userId, string key, string? value);
    Task<Dictionary<string, string>> GetValuesAsync(long botId, long userId, IReadOnlyList<string> keys);
    Task DeleteValuesAsync(long botId, long userId, IReadOnlyList<string> keys);
    Task<List<string>> GetKeysAsync(long botId, long userId);
}

public partial class BotCloudStorageService(IMongoDatabase mongoDatabase)
    : IBotCloudStorageService, ISingletonDependency
{
    public const string CollectionName = "bot_cloud_storage";
    public const int MaxKeysPerUserPerBot = 1024;
    public const int MaxKeyLength = 128;
    public const int MaxValueLength = 4096;

    [GeneratedRegex("^[A-Za-z0-9_-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidKeyRegex();

    public static void ValidateKeyOrThrow(string? key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > MaxKeyLength || !ValidKeyRegex().IsMatch(key))
        {
            WebEventsExtraRpcErrors.StorageKeyInvalid.ThrowRpcError();
        }
    }

    public static void ValidateValueOrThrow(string? value)
    {
        if (value != null && value.Length > MaxValueLength)
        {
            WebEventsExtraRpcErrors.StorageValueInvalid.ThrowRpcError();
        }
    }

    public async Task SaveValueAsync(long botId, long userId, string key, string? value)
    {
        ValidateKeyOrThrow(key);
        ValidateValueOrThrow(value);

        var collection = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        var docId = BuildId(botId, userId, key);

        if (value == null)
        {
            await collection.DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("_id", docId));
            return;
        }

        // Check if this key already exists before enforcing the 1024-key cap on inserts.
        var exists = await collection.Find(Builders<BsonDocument>.Filter.Eq("_id", docId)).AnyAsync();
        if (!exists)
        {
            var currentCount = await collection.CountDocumentsAsync(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("BotId", botId),
                Builders<BsonDocument>.Filter.Eq("UserId", userId)));
            if (currentCount >= MaxKeysPerUserPerBot)
            {
                WebEventsExtraRpcErrors.StorageKeysLimitExceeded.ThrowRpcError();
            }
        }

        await collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", docId),
            Builders<BsonDocument>.Update
                .Set("BotId", botId)
                .Set("UserId", userId)
                .Set("Key", key)
                .Set("Value", value)
                .Set("UpdatedAt", DateTime.UtcNow.ToTimestamp()),
            new UpdateOptions { IsUpsert = true });
    }

    public async Task<Dictionary<string, string>> GetValuesAsync(long botId, long userId, IReadOnlyList<string> keys)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (keys.Count == 0)
        {
            return result;
        }

        if (keys.Count > MaxKeysPerUserPerBot)
        {
            WebEventsExtraRpcErrors.StorageKeysLimitExceeded.ThrowRpcError();
        }

        var distinctKeys = new List<string>(keys.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            ValidateKeyOrThrow(key);
            if (seen.Add(key))
            {
                distinctKeys.Add(key);
                // Missing keys map to "" in Telegram's CloudStorage response.
                result[key] = string.Empty;
            }
        }

        var collection = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        var docs = await collection.Find(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("BotId", botId),
                Builders<BsonDocument>.Filter.Eq("UserId", userId),
                Builders<BsonDocument>.Filter.In("Key", distinctKeys)))
            .ToListAsync();

        foreach (var doc in docs)
        {
            if (doc.TryGetValue("Key", out var k) && k.IsString &&
                doc.TryGetValue("Value", out var v) && v.IsString)
            {
                result[k.AsString] = v.AsString;
            }
        }

        return result;
    }

    public async Task DeleteValuesAsync(long botId, long userId, IReadOnlyList<string> keys)
    {
        if (keys.Count == 0)
        {
            return;
        }

        if (keys.Count > MaxKeysPerUserPerBot)
        {
            WebEventsExtraRpcErrors.StorageKeysLimitExceeded.ThrowRpcError();
        }

        var distinctKeys = new List<string>(keys.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            ValidateKeyOrThrow(key);
            if (seen.Add(key))
            {
                distinctKeys.Add(key);
            }
        }

        await mongoDatabase.GetCollection<BsonDocument>(CollectionName)
            .DeleteManyAsync(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("BotId", botId),
                Builders<BsonDocument>.Filter.Eq("UserId", userId),
                Builders<BsonDocument>.Filter.In("Key", distinctKeys)));
    }

    public async Task<List<string>> GetKeysAsync(long botId, long userId)
    {
        var docs = await mongoDatabase.GetCollection<BsonDocument>(CollectionName)
            .Find(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("BotId", botId),
                Builders<BsonDocument>.Filter.Eq("UserId", userId)))
            .Sort(Builders<BsonDocument>.Sort.Ascending("UpdatedAt"))
            .Project(Builders<BsonDocument>.Projection.Include("Key"))
            .ToListAsync();

        var keys = new List<string>(docs.Count);
        foreach (var doc in docs)
        {
            if (doc.TryGetValue("Key", out var k) && k.IsString)
            {
                keys.Add(k.AsString);
            }
        }

        return keys;
    }

    private static string BuildId(long botId, long userId, string key) => $"{botId}:{userId}:{key}";
}
