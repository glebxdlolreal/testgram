using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.ActionBar;

/// <summary>
/// Manages per-user <c>account.toggleSponsoredMessages</c> preference and active sponsored message
/// campaigns for channels and bot chats (the "Bot ads" action bar).
/// See https://corefork.telegram.org/api/action-bar#bot-ads and https://corefork.telegram.org/api/sponsored-messages
/// </summary>
public sealed class SponsoredMessageDocument
{
    public ObjectId Id { get; set; }
    public byte[] RandomId { get; set; } = [];
    public int PeerType { get; set; }
    public long PeerId { get; set; }
    public bool Recommended { get; set; }
    public bool CanReport { get; set; } = true;
    public string Url { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string ButtonText { get; set; } = "Open";
    public string? SponsorInfo { get; set; }
    public string? AdditionalInfo { get; set; }
    public int? MinDisplayDuration { get; set; }
    public int? MaxDisplayDuration { get; set; }
    public bool Active { get; set; } = true;
    public int? ExpireDate { get; set; }
}

public interface ISponsoredMessagesService
{
    Task<bool> IsSponsoredEnabledForUserAsync(long userId);
    Task SetSponsoredEnabledForUserAsync(long userId, bool enabled);
    Task<List<SponsoredMessageDocument>> GetActiveForPeerAsync(Peer peer, int now);
    Task RecordInteractionAsync(long userId, string kind, byte[] randomId, string? option, int date);
}

public sealed class SponsoredMessagesService(IMongoDatabase mongoDatabase)
    : ISponsoredMessagesService, ISingletonDependency
{
    public const string UserSettingsCollection = "user_sponsored_settings";
    public const string CampaignsCollection = "sponsored_messages";
    public const string EventsCollection = "sponsored_message_events";

    private IMongoCollection<BsonDocument> UserSettings =>
        mongoDatabase.GetCollection<BsonDocument>(UserSettingsCollection);

    private IMongoCollection<SponsoredMessageDocument> Campaigns =>
        mongoDatabase.GetCollection<SponsoredMessageDocument>(CampaignsCollection);

    private IMongoCollection<BsonDocument> Events =>
        mongoDatabase.GetCollection<BsonDocument>(EventsCollection);

    public async Task<bool> IsSponsoredEnabledForUserAsync(long userId)
    {
        var doc = await UserSettings.Find(Builders<BsonDocument>.Filter.Eq("_id", userId)).FirstOrDefaultAsync();
        return doc != null && doc.TryGetValue("Enabled", out var enabled) && enabled.IsBoolean && enabled.AsBoolean;
    }

    public Task SetSponsoredEnabledForUserAsync(long userId, bool enabled)
    {
        var doc = new BsonDocument
        {
            ["_id"] = userId,
            ["UserId"] = userId,
            ["Enabled"] = enabled,
            ["UpdatedAt"] = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };

        return UserSettings.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", userId),
            doc,
            new ReplaceOptions { IsUpsert = true });
    }

    public async Task<List<SponsoredMessageDocument>> GetActiveForPeerAsync(Peer peer, int now)
    {
        var normalizedType = peer.PeerType == PeerType.Self ? (int)PeerType.User : (int)peer.PeerType;
        var filter = Builders<SponsoredMessageDocument>.Filter.And(
            Builders<SponsoredMessageDocument>.Filter.Eq(p => p.PeerType, normalizedType),
            Builders<SponsoredMessageDocument>.Filter.Eq(p => p.PeerId, peer.PeerId),
            Builders<SponsoredMessageDocument>.Filter.Eq(p => p.Active, true),
            Builders<SponsoredMessageDocument>.Filter.Or(
                Builders<SponsoredMessageDocument>.Filter.Eq(p => p.ExpireDate, null),
                Builders<SponsoredMessageDocument>.Filter.Gt(p => p.ExpireDate, now)));

        return await Campaigns.Find(filter).Limit(10).ToListAsync();
    }

    public Task RecordInteractionAsync(long userId, string kind, byte[] randomId, string? option, int date)
    {
        var doc = new BsonDocument
        {
            ["UserId"] = userId,
            ["Kind"] = kind,
            ["RandomId"] = new BsonBinaryData(randomId ?? []),
            ["Option"] = option != null ? new BsonString(option) : BsonNull.Value,
            ["Date"] = date
        };

        return Events.InsertOneAsync(doc);
    }
}
