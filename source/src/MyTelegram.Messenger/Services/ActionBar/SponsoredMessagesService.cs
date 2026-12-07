using System.Buffers.Binary;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.ActionBar;

/// <summary>
/// Structured text entity stored on a <see cref="SponsoredMessageDocument"/> so campaigns can be
/// seeded cleanly without hand-encoding TL vectors (raw <see cref="SponsoredMessageDocument.EntitiesBytes"/>
/// is also supported).
/// </summary>
[BsonIgnoreExtraElements]
public sealed class SponsoredMessageEntityDocument
{
    public string Type { get; set; } = string.Empty;
    public int Offset { get; set; }
    public int Length { get; set; }
    public string? Url { get; set; }
    public long? UserId { get; set; }
    public long? DocumentId { get; set; }
    public string? Language { get; set; }
    public bool Collapsed { get; set; }
}

/// <summary>
/// Manages per-user <c>account.toggleSponsoredMessages</c> preference and active sponsored message
/// campaigns for channels, channel videos, bot chats ("Bot ads" action bar), and sponsored search peers.
/// See https://corefork.telegram.org/api/action-bar#bot-ads and https://corefork.telegram.org/api/sponsored-messages
/// </summary>
[BsonIgnoreExtraElements]
public sealed class SponsoredMessageDocument
{
    public ObjectId Id { get; set; }
    public byte[] RandomId { get; set; } = [];
    public int PeerType { get; set; }
    /// <summary>Target channel/bot peer ID, or <c>0</c> for a wildcard campaign matching all eligible peers of <see cref="PeerType"/>.</summary>
    public long PeerId { get; set; }
    public List<long>? ExcludePeerIds { get; set; }
    /// <summary>True for text-only channel video overlay ads fetched with <c>msg_id</c>.</summary>
    public bool ForVideo { get; set; }
    public int Priority { get; set; }
    public bool Recommended { get; set; }
    public bool CanReport { get; set; } = true;
    public string Url { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string ButtonText { get; set; } = "Open";
    public string? SponsorInfo { get; set; }
    public string? AdditionalInfo { get; set; }
    public int? PostsBetween { get; set; }
    public int? StartDelay { get; set; }
    public int? BetweenDelay { get; set; }
    public int? MinDisplayDuration { get; set; }
    public int? MaxDisplayDuration { get; set; }
    public byte[]? EntitiesBytes { get; set; }
    public List<SponsoredMessageEntityDocument>? Entities { get; set; }
    public long? PhotoId { get; set; }
    public byte[]? PhotoBytes { get; set; }
    public long? MediaPhotoId { get; set; }
    public long? MediaDocumentId { get; set; }
    public byte[]? MediaBytes { get; set; }
    public int? ColorId { get; set; }
    public long? BackgroundEmojiId { get; set; }
    public List<long>? MentionedChannelIds { get; set; }
    public List<long>? MentionedUserIds { get; set; }
    public bool Active { get; set; } = true;
    public int? StartDate { get; set; }
    public int? ExpireDate { get; set; }
    public long ViewsCount { get; set; }
    public long ClicksCount { get; set; }
    public long ReportsCount { get; set; }
    /// <summary>
    /// Optional campaign CPM (cost per 1,000 impressions) in nanograms of TON.
    /// Channel and bot owners receive 50% of ad revenue (<c>CpmNanos / 2000</c> per unique view).
    /// See https://corefork.telegram.org/api/revenue
    /// </summary>
    public long? CpmNanos { get; set; }
    /// <summary>
    /// Optional explicit per-view owner share in nanograms of TON (overrides <see cref="CpmNanos"/> when set).
    /// </summary>
    public long? OwnerSharePerViewNanos { get; set; }
}

/// <summary>
/// Sponsored search peer returned by <c>contacts.getSponsoredPeers</c>.
/// See https://corefork.telegram.org/api/sponsored-messages#getting-sponsored-search-results
/// </summary>
[BsonIgnoreExtraElements]
public sealed class SponsoredPeerDocument
{
    public ObjectId Id { get; set; }
    public byte[] RandomId { get; set; } = [];
    public int PeerType { get; set; }
    public long PeerId { get; set; }
    /// <summary>Keywords that trigger this sponsored peer (case-insensitive match, or <c>"*"</c> wildcard).</summary>
    public List<string> Keywords { get; set; } = [];
    public string? SponsorInfo { get; set; }
    public string? AdditionalInfo { get; set; }
    public bool CanReport { get; set; } = true;
    public bool Active { get; set; } = true;
    public int? StartDate { get; set; }
    public int? ExpireDate { get; set; }
    public int Priority { get; set; }
    public long ViewsCount { get; set; }
    public long ClicksCount { get; set; }
    public long ReportsCount { get; set; }
    /// <summary>
    /// Optional campaign CPM (cost per 1,000 impressions) in nanograms of TON.
    /// Channel and bot owners receive 50% of ad revenue (<c>CpmNanos / 2000</c> per unique view).
    /// See https://corefork.telegram.org/api/revenue
    /// </summary>
    public long? CpmNanos { get; set; }
    /// <summary>
    /// Optional explicit per-view owner share in nanograms of TON (overrides <see cref="CpmNanos"/> when set).
    /// </summary>
    public long? OwnerSharePerViewNanos { get; set; }
}

public enum SponsoredAdKind
{
    Message = 0,
    Peer = 1,
    SecretTestChannel = 2
}

public sealed record SponsoredAdResolution(
    SponsoredAdKind Kind,
    bool CanReport,
    bool IsActive,
    PeerType TargetPeerType = PeerType.Empty,
    long TargetPeerId = 0,
    long OwnerSharePerViewNanos = 0);

public interface ISponsoredMessagesService
{
    Task<bool> IsSponsoredEnabledForUserAsync(long userId);
    Task SetSponsoredEnabledForUserAsync(long userId, bool enabled);
    Task<List<SponsoredMessageDocument>> GetActiveForPeerAsync(Peer peer, int now, bool forVideo = false, long userId = 0);
    Task<List<SponsoredPeerDocument>> GetActiveSponsoredPeersAsync(string normalizedQuery, long userId, int now);
    Task<SponsoredAdResolution?> ResolveActiveAdAsync(byte[] randomId, int now);
    Task<bool> IsHiddenForUserAsync(long userId, byte[] randomId);
    Task RememberDeliveryPeerAsync(long userId, byte[] randomId, Peer peer, int date);
    Task<Peer?> ResolveDeliveryPeerAsync(long userId, byte[] randomId);
    Task<bool> RecordViewAsync(long userId, byte[] randomId, SponsoredAdKind kind, int date);
    Task RecordClickAsync(long userId, byte[] randomId, SponsoredAdKind kind, bool media, bool fullscreen, int date);
    Task RecordReportAsync(long userId, byte[] randomId, SponsoredAdKind kind, string option, bool hideForUser, int date);
    Task RecordInteractionAsync(long userId, string kind, byte[] randomId, string? option, int date);
}

public sealed class SponsoredMessagesService(IMongoDatabase mongoDatabase)
    : ISponsoredMessagesService, ISingletonDependency
{
    public const string UserSettingsCollection = "user_sponsored_settings";
    public const string CampaignsCollection = "sponsored_messages";
    public const string SponsoredPeersCollection = "sponsored_peers";
    public const string HiddenAdsCollection = "sponsored_message_hidden";
    public const string EventsCollection = "sponsored_message_events";
    public const string DeliveriesCollection = "sponsored_message_deliveries";

    /// <summary>
    /// Official Telegram test channel username that always returns a test sponsored message.
    /// See https://corefork.telegram.org/api/sponsored-messages#testing-sponsored-messages
    /// </summary>
    public const string SecretAdTestChannelUsername = "SecretAdTestChannel";

    private static readonly byte[] SecretAdTestMagic = "SATC"u8.ToArray();

    private IMongoCollection<BsonDocument> UserSettings =>
        mongoDatabase.GetCollection<BsonDocument>(UserSettingsCollection);

    private IMongoCollection<SponsoredMessageDocument> Campaigns =>
        mongoDatabase.GetCollection<SponsoredMessageDocument>(CampaignsCollection);

    private IMongoCollection<SponsoredPeerDocument> SponsoredPeers =>
        mongoDatabase.GetCollection<SponsoredPeerDocument>(SponsoredPeersCollection);

    private IMongoCollection<BsonDocument> HiddenAds =>
        mongoDatabase.GetCollection<BsonDocument>(HiddenAdsCollection);

    private IMongoCollection<BsonDocument> Events =>
        mongoDatabase.GetCollection<BsonDocument>(EventsCollection);

    private IMongoCollection<BsonDocument> Deliveries =>
        mongoDatabase.GetCollection<BsonDocument>(DeliveriesCollection);

    /// <summary>
    /// Computes the channel/bot owner's 50% ad revenue share in nanograms per unique view.
    /// </summary>
    public static long CalculateOwnerSharePerViewNanos(long? cpmNanos, long? explicitShareNanos)
    {
        if (explicitShareNanos is > 0)
        {
            return explicitShareNanos.Value;
        }

        if (cpmNanos is > 0)
        {
            // 50% of (CPM / 1000 impressions) = CPM / 2000, minimum 1 nanogram when CPM > 0.
            return Math.Max(1L, cpmNanos.Value / 2000L);
        }

        return 0L;
    }

    public static byte[] CreateSecretAdTestRandomId(long channelId, bool forVideo)
    {
        var bytes = new byte[16];
        SecretAdTestMagic.CopyTo(bytes, 0);
        bytes[4] = forVideo ? (byte)2 : (byte)1;
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(8, 8), channelId);
        return bytes;
    }

    public static bool TryParseSecretAdTestRandomId(ReadOnlySpan<byte> randomId, out long channelId, out bool forVideo)
    {
        channelId = 0;
        forVideo = false;
        if (randomId.Length != 16 || !randomId[..4].SequenceEqual(SecretAdTestMagic))
        {
            return false;
        }

        if (randomId[4] is not (1 or 2) || randomId[5] != 0 || randomId[6] != 0 || randomId[7] != 0)
        {
            return false;
        }

        var id = BinaryPrimitives.ReadInt64BigEndian(randomId.Slice(8, 8));
        if (id <= 0)
        {
            return false;
        }

        channelId = id;
        forVideo = randomId[4] == 2;
        return true;
    }

    public static SponsoredMessageDocument BuildSecretAdTestCampaign(long channelId, bool forVideo)
    {
        var randomId = CreateSecretAdTestRandomId(channelId, forVideo);
        if (forVideo)
        {
            return new SponsoredMessageDocument
            {
                RandomId = randomId,
                PeerType = (int)PeerType.Channel,
                PeerId = channelId,
                ForVideo = true,
                Recommended = false,
                CanReport = true,
                Url = $"https://t.me/{SecretAdTestChannelUsername}",
                Title = "Telegram Video Ad (Test)",
                Message = "This is a test sponsored video advertisement for SecretAdTestChannel.",
                ButtonText = "Open",
                SponsorInfo = "Telegram Ad Platform (Test)",
                AdditionalInfo = "Test video ad returned automatically for SecretAdTestChannel.",
                MinDisplayDuration = 5,
                MaxDisplayDuration = 10,
                StartDelay = 5,
                BetweenDelay = 10,
                Active = true
            };
        }

        return new SponsoredMessageDocument
        {
            RandomId = randomId,
            PeerType = (int)PeerType.Channel,
            PeerId = channelId,
            ForVideo = false,
            Recommended = false,
            CanReport = true,
            Url = $"https://t.me/{SecretAdTestChannelUsername}",
            Title = "Telegram Ad Platform (Test)",
            Message = "This is a test sponsored message for SecretAdTestChannel.",
            Entities =
            [
                new SponsoredMessageEntityDocument { Type = "bold", Offset = 10, Length = 22 }
            ],
            ColorId = 5,
            ButtonText = "View Channel",
            SponsorInfo = "Telegram Ad Platform (Test)",
            AdditionalInfo = "Test sponsored message returned automatically for SecretAdTestChannel.",
            PostsBetween = 5,
            Active = true
        };
    }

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

    public async Task<List<SponsoredMessageDocument>> GetActiveForPeerAsync(
        Peer peer,
        int now,
        bool forVideo = false,
        long userId = 0)
    {
        var normalizedType = peer.PeerType == PeerType.Self ? (int)PeerType.User : (int)peer.PeerType;
        var fb = Builders<SponsoredMessageDocument>.Filter;

        var forVideoFilter = forVideo
            ? fb.Eq(p => p.ForVideo, true)
            : fb.Or(fb.Eq(p => p.ForVideo, false), fb.Exists("ForVideo", false));

        var startDateFilter = fb.Or(
            fb.Eq(p => p.StartDate, null),
            fb.Exists("StartDate", false),
            fb.Lte(p => p.StartDate, now));

        var expireDateFilter = fb.Or(
            fb.Eq(p => p.ExpireDate, null),
            fb.Exists("ExpireDate", false),
            fb.Gt(p => p.ExpireDate, now));

        var filter = fb.And(
            fb.Eq(p => p.PeerType, normalizedType),
            fb.In(p => p.PeerId, [peer.PeerId, 0L]),
            forVideoFilter,
            fb.Eq(p => p.Active, true),
            startDateFilter,
            expireDateFilter);

        var candidates = await Campaigns.Find(filter).Limit(50).ToListAsync();
        if (candidates.Count == 0)
        {
            return [];
        }

        var hidden = userId > 0 ? await GetHiddenRandomIdsAsync(userId) : [];

        return candidates
            .Where(c => c.RandomId is { Length: > 0 })
            .Where(c => c.ExcludePeerIds == null || !c.ExcludePeerIds.Contains(peer.PeerId))
            .Where(c => hidden.Count == 0 || !hidden.Contains(Convert.ToHexString(c.RandomId)))
            .OrderByDescending(c => c.PeerId == peer.PeerId ? 1 : 0)
            .ThenByDescending(c => c.Priority)
            .Take(10)
            .ToList();
    }

    public async Task<List<SponsoredPeerDocument>> GetActiveSponsoredPeersAsync(
        string normalizedQuery,
        long userId,
        int now)
    {
        if (string.IsNullOrWhiteSpace(normalizedQuery))
        {
            return [];
        }

        var fb = Builders<SponsoredPeerDocument>.Filter;
        var startDateFilter = fb.Or(
            fb.Eq(p => p.StartDate, null),
            fb.Exists("StartDate", false),
            fb.Lte(p => p.StartDate, now));

        var expireDateFilter = fb.Or(
            fb.Eq(p => p.ExpireDate, null),
            fb.Exists("ExpireDate", false),
            fb.Gt(p => p.ExpireDate, now));

        var filter = fb.And(
            fb.Eq(p => p.Active, true),
            startDateFilter,
            expireDateFilter);

        var candidates = await SponsoredPeers.Find(filter).Limit(100).ToListAsync();
        if (candidates.Count == 0)
        {
            return [];
        }

        var hidden = userId > 0 ? await GetHiddenRandomIdsAsync(userId) : [];

        return candidates
            .Where(p => p.RandomId is { Length: > 0 } && p.PeerId > 0)
            .Where(p => MatchesKeywords(p.Keywords, normalizedQuery))
            .Where(p => hidden.Count == 0 || !hidden.Contains(Convert.ToHexString(p.RandomId)))
            .OrderByDescending(p => p.Priority)
            .Take(10)
            .ToList();
    }

    public async Task<SponsoredAdResolution?> ResolveActiveAdAsync(byte[] randomId, int now)
    {
        if (randomId is not { Length: > 0 })
        {
            return null;
        }

        if (TryParseSecretAdTestRandomId(randomId, out var testChannelId, out _))
        {
            return new SponsoredAdResolution(
                SponsoredAdKind.SecretTestChannel,
                CanReport: true,
                IsActive: true,
                TargetPeerType: PeerType.Channel,
                TargetPeerId: testChannelId,
                OwnerSharePerViewNanos: 0);
        }

        var campaign = await Campaigns.Find(Builders<SponsoredMessageDocument>.Filter.Eq(p => p.RandomId, randomId))
            .FirstOrDefaultAsync();
        if (campaign != null)
        {
            var isActive = campaign.Active
                && (!campaign.StartDate.HasValue || campaign.StartDate.Value <= now)
                && (!campaign.ExpireDate.HasValue || campaign.ExpireDate.Value > now);
            var targetPeerType = Enum.IsDefined(typeof(PeerType), campaign.PeerType)
                ? (PeerType)campaign.PeerType
                : PeerType.Empty;
            var ownerShare = CalculateOwnerSharePerViewNanos(campaign.CpmNanos, campaign.OwnerSharePerViewNanos);
            return new SponsoredAdResolution(
                SponsoredAdKind.Message,
                campaign.CanReport,
                isActive,
                TargetPeerType: targetPeerType,
                TargetPeerId: campaign.PeerId,
                OwnerSharePerViewNanos: ownerShare);
        }

        var sponsoredPeer = await SponsoredPeers.Find(Builders<SponsoredPeerDocument>.Filter.Eq(p => p.RandomId, randomId))
            .FirstOrDefaultAsync();
        if (sponsoredPeer != null)
        {
            var isActive = sponsoredPeer.Active
                && (!sponsoredPeer.StartDate.HasValue || sponsoredPeer.StartDate.Value <= now)
                && (!sponsoredPeer.ExpireDate.HasValue || sponsoredPeer.ExpireDate.Value > now);
            return new SponsoredAdResolution(SponsoredAdKind.Peer, sponsoredPeer.CanReport, isActive);
        }

        return null;
    }

    public async Task<bool> IsHiddenForUserAsync(long userId, byte[] randomId)
    {
        if (userId <= 0 || randomId is not { Length: > 0 })
        {
            return false;
        }

        var id = BuildHiddenDocId(userId, randomId);
        return await HiddenAds.Find(Builders<BsonDocument>.Filter.Eq("_id", id)).AnyAsync();
    }

    public Task RememberDeliveryPeerAsync(long userId, byte[] randomId, Peer peer, int date)
    {
        if (userId <= 0 || randomId is not { Length: > 0 } || peer.PeerId <= 0)
        {
            return Task.CompletedTask;
        }

        var id = BuildHiddenDocId(userId, randomId);
        var normalizedType = peer.PeerType == PeerType.Self ? (int)PeerType.User : (int)peer.PeerType;
        var doc = new BsonDocument
        {
            ["_id"] = id,
            ["UserId"] = userId,
            ["PeerType"] = normalizedType,
            ["PeerId"] = peer.PeerId,
            ["Date"] = date
        };

        return Deliveries.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", id),
            doc,
            new ReplaceOptions { IsUpsert = true });
    }

    public async Task<Peer?> ResolveDeliveryPeerAsync(long userId, byte[] randomId)
    {
        if (userId <= 0 || randomId is not { Length: > 0 })
        {
            return null;
        }

        var id = BuildHiddenDocId(userId, randomId);
        var doc = await Deliveries.Find(Builders<BsonDocument>.Filter.Eq("_id", id)).FirstOrDefaultAsync();
        if (doc == null)
        {
            return null;
        }

        var peerTypeInt = doc.TryGetValue("PeerType", out var pt) && (pt.IsInt32 || pt.IsInt64) ? pt.ToInt32() : 0;
        var peerId = doc.TryGetValue("PeerId", out var pi) && (pi.IsInt64 || pi.IsInt32) ? pi.ToInt64() : 0L;
        if (peerId <= 0 || !Enum.IsDefined(typeof(PeerType), peerTypeInt))
        {
            return null;
        }

        return new Peer((PeerType)peerTypeInt, peerId);
    }

    public async Task<bool> RecordViewAsync(long userId, byte[] randomId, SponsoredAdKind kind, int date)
    {
        var viewKey = $"view:{userId}:{Convert.ToHexString(randomId)}";
        var doc = new BsonDocument
        {
            ["_id"] = viewKey,
            ["UserId"] = userId,
            ["Kind"] = "view",
            ["AdKind"] = kind.ToString(),
            ["RandomId"] = new BsonBinaryData(randomId),
            ["Option"] = BsonNull.Value,
            ["Date"] = date
        };

        try
        {
            await Events.InsertOneAsync(doc);
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }

        await IncrementCounterAsync(kind, randomId, "ViewsCount");
        return true;
    }

    public async Task RecordClickAsync(
        long userId,
        byte[] randomId,
        SponsoredAdKind kind,
        bool media,
        bool fullscreen,
        int date)
    {
        var doc = new BsonDocument
        {
            ["UserId"] = userId,
            ["Kind"] = "click",
            ["AdKind"] = kind.ToString(),
            ["RandomId"] = new BsonBinaryData(randomId),
            ["Media"] = media,
            ["Fullscreen"] = fullscreen,
            ["Option"] = $"media={media};fullscreen={fullscreen}",
            ["Date"] = date
        };

        await Events.InsertOneAsync(doc);
        await IncrementCounterAsync(kind, randomId, "ClicksCount");
    }

    public async Task RecordReportAsync(
        long userId,
        byte[] randomId,
        SponsoredAdKind kind,
        string option,
        bool hideForUser,
        int date)
    {
        var doc = new BsonDocument
        {
            ["UserId"] = userId,
            ["Kind"] = "report",
            ["AdKind"] = kind.ToString(),
            ["RandomId"] = new BsonBinaryData(randomId),
            ["Option"] = option,
            ["Date"] = date
        };

        await Events.InsertOneAsync(doc);
        await IncrementCounterAsync(kind, randomId, "ReportsCount");

        if (hideForUser)
        {
            var hiddenId = BuildHiddenDocId(userId, randomId);
            var hiddenDoc = new BsonDocument
            {
                ["_id"] = hiddenId,
                ["UserId"] = userId,
                ["RandomIdHex"] = Convert.ToHexString(randomId),
                ["RandomId"] = new BsonBinaryData(randomId),
                ["Option"] = option,
                ["Date"] = date
            };
            await HiddenAds.ReplaceOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", hiddenId),
                hiddenDoc,
                new ReplaceOptions { IsUpsert = true });
        }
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

    private async Task<HashSet<string>> GetHiddenRandomIdsAsync(long userId)
    {
        var docs = await HiddenAds.Find(Builders<BsonDocument>.Filter.Eq("UserId", userId))
            .Project(Builders<BsonDocument>.Projection.Include("RandomIdHex"))
            .ToListAsync();

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in docs)
        {
            if (doc.TryGetValue("RandomIdHex", out var hex) && hex.IsString)
            {
                set.Add(hex.AsString);
            }
        }

        return set;
    }

    private Task IncrementCounterAsync(SponsoredAdKind kind, byte[] randomId, string fieldName)
    {
        return kind switch
        {
            SponsoredAdKind.Message => Campaigns.UpdateOneAsync(
                Builders<SponsoredMessageDocument>.Filter.Eq(p => p.RandomId, randomId),
                Builders<SponsoredMessageDocument>.Update.Inc(fieldName, 1L)),
            SponsoredAdKind.Peer => SponsoredPeers.UpdateOneAsync(
                Builders<SponsoredPeerDocument>.Filter.Eq(p => p.RandomId, randomId),
                Builders<SponsoredPeerDocument>.Update.Inc(fieldName, 1L)),
            _ => Task.CompletedTask
        };
    }

    private static string BuildHiddenDocId(long userId, byte[] randomId) =>
        $"{userId}:{Convert.ToHexString(randomId)}";

    private static bool MatchesKeywords(List<string>? keywords, string normalizedQuery)
    {
        if (keywords == null || keywords.Count == 0)
        {
            return false;
        }

        foreach (var raw in keywords)
        {
            var kw = raw?.Trim();
            if (string.IsNullOrEmpty(kw))
            {
                continue;
            }

            if (kw == "*")
            {
                return true;
            }

            if (normalizedQuery.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                kw.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
