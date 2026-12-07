using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>Snapshot of the user's own contact recently shared with a bot via <c>web_app_request_phone</c>.</summary>
public sealed record RequestedContactSnapshot(
    long UserId,
    string PhoneNumber,
    string FirstName,
    string? LastName,
    int AuthDate);

/// <summary>
/// Tracks recent self-contact shares to bots so <c>bots.invokeWebViewCustomMethod("getRequestedContact")</c>
/// (polled by <c>telegram-web-app.js</c> after <c>phone_requested</c>) can return the signed payload.
/// </summary>
public interface IBotRequestedContactStore
{
    Task RecordAsync(long botId, long userId, string phoneNumber, string firstName, string? lastName, int authDate);
    Task<RequestedContactSnapshot?> GetValidAsync(long botId, long userId, int now);
}

public class BotRequestedContactStore(IMongoDatabase mongoDatabase)
    : IBotRequestedContactStore, ISingletonDependency
{
    public const string CollectionName = "bot_requested_contacts";
    private const int TtlSeconds = 300;

    public async Task RecordAsync(long botId, long userId, string phoneNumber, string firstName, string? lastName, int authDate)
    {
        var id = $"{botId}:{userId}";
        await mongoDatabase.GetCollection<BsonDocument>(CollectionName).UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", id),
            Builders<BsonDocument>.Update
                .Set("BotId", botId)
                .Set("UserId", userId)
                .Set("PhoneNumber", phoneNumber ?? string.Empty)
                .Set("FirstName", firstName ?? string.Empty)
                .Set("LastName", lastName ?? string.Empty)
                .Set("AuthDate", authDate)
                .Set("ExpiresAt", authDate + TtlSeconds),
            new UpdateOptions { IsUpsert = true });
    }

    public async Task<RequestedContactSnapshot?> GetValidAsync(long botId, long userId, int now)
    {
        var id = $"{botId}:{userId}";
        var doc = await mongoDatabase.GetCollection<BsonDocument>(CollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("_id", id))
            .FirstOrDefaultAsync();
        if (doc == null)
        {
            return null;
        }

        var expiresAt = GetInt32(doc, "ExpiresAt");
        if (expiresAt > 0 && expiresAt < now)
        {
            return null;
        }

        var phone = doc.TryGetValue("PhoneNumber", out var p) && p.IsString ? p.AsString : string.Empty;
        var firstName = doc.TryGetValue("FirstName", out var f) && f.IsString ? f.AsString : string.Empty;
        var lastName = doc.TryGetValue("LastName", out var l) && l.IsString && !string.IsNullOrEmpty(l.AsString)
            ? l.AsString
            : null;
        var authDate = GetInt32(doc, "AuthDate");

        return new RequestedContactSnapshot(userId, phone, firstName, lastName, authDate > 0 ? authDate : now);
    }

    private static int GetInt32(BsonDocument doc, string name)
    {
        if (!doc.TryGetValue(name, out var value))
        {
            return 0;
        }

        return value.BsonType switch
        {
            BsonType.Int32 => value.AsInt32,
            BsonType.Int64 => (int)value.AsInt64,
            BsonType.Double => (int)value.AsDouble,
            _ => 0
        };
    }
}
