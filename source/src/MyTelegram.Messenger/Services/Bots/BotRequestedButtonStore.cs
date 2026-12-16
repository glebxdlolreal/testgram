using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>Stored peer-request button prepared by a bot via <c>bots.requestWebViewButton</c>.</summary>
public sealed record StoredRequestedWebViewButton(
    string WebappReqId,
    long BotId,
    long UserId,
    int ButtonId,
    string Text,
    IKeyboardButtonStyle? Style,
    IRequestPeerType PeerType,
    int MaxQuantity,
    bool NameRequested,
    bool UsernameRequested,
    bool PhotoRequested,
    int ExpireDate, long? AccessBotId = null);

/// <summary>
/// Persists Mini App peer-request buttons prepared by <c>bots.requestWebViewButton</c> and fetched
/// by <c>bots.getRequestedWebViewButton</c> / <c>messages.sendBotRequestedPeer(webapp_req_id)</c>.
/// See https://corefork.telegram.org/api/bots/buttons#requesting-peers-via-mini-apps
/// </summary>
public interface IBotRequestedButtonStore
{
    Task<string> CreateAsync(long botId, long userId, TKeyboardButton button, long? accessBotId = null);
    Task<StoredRequestedWebViewButton?> GetAsync(long botId, long userId, string webappReqId);
    Task<StoredRequestedWebViewButton?> ConsumeAsync(long botId, long userId, string webappReqId);
}

public class BotRequestedButtonStore(IMongoDatabase mongoDatabase)
    : IBotRequestedButtonStore, ISingletonDependency
{
    public const string CollectionName = "bot_webview_requested_buttons";
    private static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    public async Task<string> CreateAsync(long botId, long userId, TKeyboardButton button, long? accessBotId = null)
    {
        var (buttonId, peerType, maxQuantity, nameRequested, usernameRequested, photoRequested) = button.Type switch
        {
            TInputButtonTypeRequestPeer inp => (inp.ButtonId, inp.PeerType, inp.MaxQuantity, inp.NameRequested, inp.UsernameRequested, inp.PhotoRequested),
            TButtonTypeRequestPeer req => (req.ButtonId, req.PeerType, req.MaxQuantity, false, false, false),
            _ => throw new ArgumentException("Expected request peer button type.", nameof(button))
        };

        var reqId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var now = DateTime.UtcNow.ToTimestamp();
        var expireDate = DateTime.UtcNow.Add(Retention).ToTimestamp();

        var doc = new BsonDocument
        {
            ["_id"] = reqId,
            ["webapp_req_id"] = reqId,
            ["BotId"] = botId,
            ["UserId"] = userId,
            ["button_id"] = buttonId,
            ["text"] = button.Text ?? string.Empty,
            ["style"] = button.Style != null ? new BsonBinaryData(button.Style.ToBytes()) : BsonNull.Value,
            ["peer_type"] = new BsonBinaryData(peerType.ToBytes()),
            ["max_quantity"] = maxQuantity,
            ["name_requested"] = nameRequested,
            ["username_requested"] = usernameRequested,
            ["photo_requested"] = photoRequested,
            ["created_at"] = now,
            ["expire_date"] = expireDate
        };

        if (accessBotId.HasValue && botId == MyTelegramConsts.BotFatherUserId)
        {
            doc["access_bot_id"] = accessBotId.Value;
            doc["expire_date"] = now + 600;
        }
        await mongoDatabase.GetCollection<BsonDocument>(CollectionName).InsertOneAsync(doc);
        return reqId;
    }

    public async Task<StoredRequestedWebViewButton?> GetAsync(long botId, long userId, string webappReqId)
    {
        if (string.IsNullOrWhiteSpace(webappReqId))
        {
            return null;
        }

        var filter = BuildFilter(botId, userId, webappReqId);
        var collection = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        var doc = await collection.Find(filter).FirstOrDefaultAsync();
        if (doc == null)
        {
            return null;
        }

        var parsed = Parse(doc);
        if (parsed == null || (parsed.ExpireDate > 0 && parsed.ExpireDate < DateTime.UtcNow.ToTimestamp()))
        {
            await collection.DeleteOneAsync(filter);
            return null;
        }

        return parsed;
    }

    public async Task<StoredRequestedWebViewButton?> ConsumeAsync(long botId, long userId, string webappReqId)
    {
        if (string.IsNullOrWhiteSpace(webappReqId))
        {
            return null;
        }

        var filter = BuildFilter(botId, userId, webappReqId);
        var doc = await mongoDatabase.GetCollection<BsonDocument>(CollectionName)
            .FindOneAndDeleteAsync(filter);
        if (doc == null)
        {
            return null;
        }

        var parsed = Parse(doc);
        if (parsed == null || (parsed.ExpireDate > 0 && parsed.ExpireDate < DateTime.UtcNow.ToTimestamp()))
        {
            return null;
        }

        return parsed;
    }

    private static FilterDefinition<BsonDocument> BuildFilter(long botId, long userId, string webappReqId)
    {
        return Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("_id", webappReqId),
            Builders<BsonDocument>.Filter.Eq("BotId", botId),
            Builders<BsonDocument>.Filter.Eq("UserId", userId));
    }

    private static StoredRequestedWebViewButton? Parse(BsonDocument doc)
    {
        var peerType = ReadObject<IRequestPeerType>(doc, "peer_type");
        if (peerType == null)
        {
            return null;
        }

        return new StoredRequestedWebViewButton(
            WebappReqId: doc.TryGetValue("webapp_req_id", out var id) && id.IsString ? id.AsString : string.Empty,
            BotId: GetInt64(doc, "BotId"),
            UserId: GetInt64(doc, "UserId"),
            ButtonId: GetInt32(doc, "button_id"),
            Text: doc.TryGetValue("text", out var t) && t.IsString ? t.AsString : string.Empty,
            Style: ReadObject<IKeyboardButtonStyle>(doc, "style"),
            PeerType: peerType,
            MaxQuantity: Math.Max(1, GetInt32(doc, "max_quantity")),
            NameRequested: doc.TryGetValue("name_requested", out var nr) && nr.IsBoolean && nr.AsBoolean,
            UsernameRequested: doc.TryGetValue("username_requested", out var ur) && ur.IsBoolean && ur.AsBoolean,
            PhotoRequested: doc.TryGetValue("photo_requested", out var pr) && pr.IsBoolean && pr.AsBoolean,
            ExpireDate: GetInt32(doc, "expire_date"),
            AccessBotId: doc.Contains("access_bot_id") ? GetInt64(doc, "access_bot_id") : null);
    }

    private static T? ReadObject<T>(BsonDocument doc, string name) where T : class, IObject
    {
        if (!doc.TryGetValue(name, out var value) || value.BsonType != BsonType.Binary)
        {
            return null;
        }

        var bytes = value.AsBsonBinaryData.Bytes;
        if (bytes.Length == 0)
        {
            return null;
        }

        var buffer = new ReadOnlyMemory<byte>(bytes);
        return buffer.Read<T>();
    }

    private static int GetInt32(BsonDocument doc, string name) => (int)GetInt64(doc, name);

    private static long GetInt64(BsonDocument doc, string name)
    {
        if (!doc.TryGetValue(name, out var value))
        {
            return 0;
        }

        return value.BsonType switch
        {
            BsonType.Int32 => value.AsInt32,
            BsonType.Int64 => value.AsInt64,
            BsonType.Double => (long)value.AsDouble,
            _ => 0
        };
    }
}
