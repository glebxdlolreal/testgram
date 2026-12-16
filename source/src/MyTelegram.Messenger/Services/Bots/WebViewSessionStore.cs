using MongoDB.Bson;
using MongoDB.Driver;
using Microsoft.Extensions.Options;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>
/// Tracks open mini app (webview) sessions, resolves the URL a client should load, and fetches the
/// bot's token for signing <c>tgWebAppData</c>.
/// </summary>
public interface IWebViewSessionStore
{
    /// <summary>Opens an interactive webview session (for <c>messages.requestWebView</c>) and returns its query id.</summary>
    Task<long> CreateSessionAsync(
        long botId,
        long userId,
        Peer peer,
        string url,
        bool silent = false,
        IInputReplyTo? replyTo = null,
        Peer? sendAs = null);

    /// <summary>
    /// Extends a session's deadline and updates its delivery options. Returns false when the id is
    /// unknown, belongs to a different user/bot, or has already expired (<c>QUERY_ID_INVALID</c>).
    /// </summary>
    Task<bool> ProlongSessionAsync(
        long queryId,
        long userId,
        long botId,
        bool? silent = null,
        IInputReplyTo? replyTo = null,
        Peer? sendAs = null);

    /// <summary>
    /// Resolves the mini app URL for a bot. Returns null when the bot's owner has not configured
    /// one, which callers surface as BOT_INVALID or BOT_WEBVIEW_DISABLED.
    /// </summary>
    Task<string?> ResolveBotUrlAsync(long botId, string? requestedUrl = null, string? shortName = null);

    /// <summary>Returns the bot's BotFather token used to sign <c>tgWebAppData</c>, or null if none.</summary>
    Task<string?> GetBotTokenAsync(long botId);

    Task<(string? Token, bool SameOrigin)> GetLaunchSettingsAsync(long botId);

    Task<(string? Url, string? Mode)> ResolveMainAppAsync(long botId);
}

public class WebViewSessionStore(
    IMongoDatabase mongoDatabase,
    IOptions<MyTelegramMessengerServerOptions> options) : IWebViewSessionStore, ISingletonDependency
{
    public const string CollectionName = "web_view_sessions";

    public async Task<long> CreateSessionAsync(
        long botId,
        long userId,
        Peer peer,
        string url,
        bool silent = false,
        IInputReplyTo? replyTo = null,
        Peer? sendAs = null)
    {
        var queryId = Random.Shared.NextInt64(1, long.MaxValue);
        var timeout = options.Value.WebApps.SessionTimeoutSeconds;

        var doc = new BsonDocument
        {
            ["_id"] = $"webview-{queryId}",
            ["query_id"] = queryId,
            ["bot_id"] = botId,
            ["user_id"] = userId,
            ["peer_id"] = peer.PeerId,
            ["peer_type"] = (int)peer.PeerType,
            ["url"] = url,
            ["silent"] = silent,
            ["reply_to"] = replyTo != null ? new BsonBinaryData(replyTo.ToBytes()) : BsonNull.Value,
            ["send_as_peer_type"] = sendAs != null ? (BsonValue)(int)sendAs.PeerType : BsonNull.Value,
            ["send_as_peer_id"] = sendAs != null ? (BsonValue)sendAs.PeerId : BsonNull.Value,
            ["created_at"] = DateTime.UtcNow.ToTimestamp(),
            ["expires_at"] = DateTime.UtcNow.AddSeconds(timeout).ToTimestamp()
        };

        await mongoDatabase.GetCollection<BsonDocument>(CollectionName).InsertOneAsync(doc);

        return queryId;
    }

    public async Task<bool> ProlongSessionAsync(
        long queryId,
        long userId,
        long botId,
        bool? silent = null,
        IInputReplyTo? replyTo = null,
        Peer? sendAs = null)
    {
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("query_id", queryId),
            Builders<BsonDocument>.Filter.Eq("user_id", userId),
            Builders<BsonDocument>.Filter.Eq("bot_id", botId));

        var collection = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        var session = await collection.Find(filter).FirstOrDefaultAsync();
        if (session == null)
        {
            return false;
        }

        var now = DateTime.UtcNow.ToTimestamp();
        if (GetInt32(session, "expires_at") < now)
        {
            await collection.DeleteOneAsync(filter);
            return false;
        }

        var update = Builders<BsonDocument>.Update
            .Set("expires_at", DateTime.UtcNow.AddSeconds(options.Value.WebApps.SessionTimeoutSeconds).ToTimestamp());

        if (silent.HasValue)
        {
            update = update.Set("silent", silent.Value);
        }

        if (replyTo != null)
        {
            update = update.Set("reply_to", new BsonBinaryData(replyTo.ToBytes()));
        }

        if (sendAs != null)
        {
            update = update
                .Set("send_as_peer_type", (int)sendAs.PeerType)
                .Set("send_as_peer_id", sendAs.PeerId);
        }

        await collection.UpdateOneAsync(filter, update);

        return true;
    }

    public async Task<string?> ResolveBotUrlAsync(long botId, string? requestedUrl = null, string? shortName = null)
    {
        if (botId == MyTelegramConsts.BotFatherUserId)
        {
            var domain = options.Value.BotFatherDomain;
            var url = $"https://{domain}/";
            return Uri.CheckHostName(domain) == UriHostNameType.Dns && shortName == null &&
                   (string.IsNullOrEmpty(requestedUrl) || requestedUrl == url || requestedUrl == url.TrimEnd('/'))
                ? url : null;
        }

        if (!string.IsNullOrEmpty(requestedUrl))
        {
            return requestedUrl;
        }

        if (shortName != null)
        {
            var botApp = await mongoDatabase.GetCollection<BsonDocument>("bot_apps")
                .Find(Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Eq("bot_id", botId),
                    Builders<BsonDocument>.Filter.Eq("short_name", shortName)))
                .FirstOrDefaultAsync();

            return GetUrl(botApp);
        }

        return (await ResolveMainAppAsync(botId)).Url;
    }

    public async Task<(string? Url, string? Mode)> ResolveMainAppAsync(long botId)
    {
        if (botId == MyTelegramConsts.BotFatherUserId) return (await ResolveBotUrlAsync(botId), null);
        var botState = await mongoDatabase.GetCollection<BsonDocument>("botfather-bot-state")
            .Find(Builders<BsonDocument>.Filter.Eq("BotUserId", botId))
            .Project(Builders<BsonDocument>.Projection.Include("MainAppUrl").Include("MainAppMode"))
            .FirstOrDefaultAsync();
        if (botState == null || !botState.TryGetValue("MainAppUrl", out var url) || !url.IsString ||
            string.IsNullOrEmpty(url.AsString)) return (null, null);
        return (url.AsString, botState.TryGetValue("MainAppMode", out var mode) && mode.IsString ? mode.AsString : null);
    }

    public async Task<string?> GetBotTokenAsync(long botId) => (await GetLaunchSettingsAsync(botId)).Token;

    internal static bool RestrictsOrigin(BsonDocument? state) =>
        state?.GetValue("SameOrigin", true) is not BsonBoolean { Value: false };

    public async Task<(string? Token, bool SameOrigin)> GetLaunchSettingsAsync(long botId)
    {
        if (botId == MyTelegramConsts.BotFatherUserId)
        {
            var app = await mongoDatabase.GetCollection<BsonDocument>("botfather-mini-app")
                .Find(new BsonDocument { { "_id", botId }, { "Url", $"https://{options.Value.BotFatherDomain}/" } })
                .FirstOrDefaultAsync();
            if (app?.GetValue("SigningKey", "").AsString is { Length: 64 } key) return (key, true);
            RpcErrors.RpcErrors400.BotWebviewDisabled.ThrowRpcError();
        }

        var botState = await mongoDatabase.GetCollection<BsonDocument>("botfather-bot-state")
            .Find(Builders<BsonDocument>.Filter.Eq("BotUserId", botId))
            .Project(Builders<BsonDocument>.Projection.Include("Token").Include("SameOrigin"))
            .FirstOrDefaultAsync();
        var token = botState?.GetValue("Token", BsonNull.Value) as BsonString;
        return (token?.Value is { Length: > 0 } value ? value : null, RestrictsOrigin(botState));
    }

    private static string? GetUrl(BsonDocument? document)
    {
        if (document != null && document.TryGetValue("url", out var value) && value.IsString &&
            !string.IsNullOrEmpty(value.AsString))
        {
            return value.AsString;
        }

        return null;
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
