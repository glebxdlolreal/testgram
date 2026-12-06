using MongoDB.Bson;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Services.Boosts;

/// <summary>
/// Normalized view of a row in the <c>channel_boosts</c> collection, tolerating legacy document layouts
/// (string or ObjectId <c>_id</c>, Int32/Int64/ISODate timestamps, missing optional fields).
/// See https://corefork.telegram.org/api/boost
/// </summary>
public sealed record ParsedBoostDocument(
    BsonValue RawId,
    string Id,
    long ChannelId,
    long UserId,
    int Slot,
    int Date,
    int Expires,
    int? CooldownUntilDate,
    int Multiplier,
    long? Stars,
    bool Gift,
    bool Giveaway,
    bool Unclaimed,
    int? GiveawayMsgId,
    string? UsedGiftSlug,
    string? Source,
    string? SlotOrigin,
    bool IsSlot,
    bool ExpiryNotified,
    bool? SlugUsed = null,
    long CreatorUserId = 0)
{
    public bool IsActive(int now) => Expires > now;

    /// <summary>
    /// True when this row represents a user's personal <c>MyBoost</c> slot (from their Premium subscription
    /// or from sending/receiving a Premium gift), rather than a channel-created giveaway or channel gift code boost.
    /// </summary>
    public bool IsUserSlot =>
        !Giveaway &&
        !Unclaimed &&
        UserId > 0 &&
        !string.Equals(Source, "giveaway", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(Source, "channel_gift", StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrEmpty(UsedGiftSlug) &&
        (IsSlot || Slot > 0 || (!Gift && Slot == 0));

    /// <summary>
    /// True when this boost came from a gift code or giveaway created by the channel/supergroup.
    /// Matches <c>premium.getBoostsList(gifts=true)</c> and <c>premium.boostsStatus.gift_boosts</c>.
    /// </summary>
    public bool IsChannelGiftOrGiveaway =>
        Giveaway ||
        string.Equals(Source, "giveaway", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Source, "channel_gift", StringComparison.OrdinalIgnoreCase) ||
        (!IsUserSlot && (Gift || !string.IsNullOrEmpty(UsedGiftSlug)));

    public TBoost ToTBoost(long viewerUserId, bool removed = false)
    {
        var isGiveaway = Giveaway || string.Equals(Source, "giveaway", StringComparison.OrdinalIgnoreCase);
        var isChannelGift = !isGiveaway && IsChannelGiftOrGiveaway;

        // Shared flag bit 2 in TBoost: Giveaway and GiveawayMsgId MUST move together or
        // TBoost.Serialize throws InvalidOperationException on GiveawayMsgId.Value.
        int? giveawayMsgId = isGiveaway
            ? (GiveawayMsgId is > 0 ? GiveawayMsgId.Value : 1)
            : null;

        long? userId = !Unclaimed && UserId > 0 ? UserId : null;

        // UsedGiftSlug is only revealed if gift/giveaway AND:
        // - the gift code has already been redeemed (SlugUsed == true, or legacy doc without SlugUsed where !Unclaimed), OR
        // - it belongs to the viewer (winner / direct recipient), OR
        // - it is an unclaimed giveaway code viewed by the giveaway creator.
        // Never expose an unredeemed winner/recipient gift code to other channel admins.
        var isSlugClaimed = SlugUsed ?? !Unclaimed;
        var isViewerRecipient = viewerUserId > 0 && UserId > 0 && UserId == viewerUserId;
        var isViewerUnclaimedCreator = Unclaimed && viewerUserId > 0 && CreatorUserId > 0 && CreatorUserId == viewerUserId;
        string? usedGiftSlug = (isGiveaway || isChannelGift) &&
                               !string.IsNullOrEmpty(UsedGiftSlug) &&
                               (isSlugClaimed || isViewerRecipient || isViewerUnclaimedCreator)
            ? UsedGiftSlug
            : null;

        return new TBoost
        {
            Id = Id,
            Gift = isChannelGift,
            Giveaway = isGiveaway,
            Unclaimed = Unclaimed,
            UserId = userId,
            GiveawayMsgId = giveawayMsgId,
            Date = Date,
            Expires = removed ? 0 : Expires,
            UsedGiftSlug = usedGiftSlug,
            Multiplier = Multiplier > 1 ? Multiplier : null,
            Stars = Stars is > 0 ? Stars : null
        };
    }

    public TMyBoost ToTMyBoost(int now)
    {
        var occupied = ChannelId > 0;
        var cooldown = occupied && CooldownUntilDate is > 0 && CooldownUntilDate.Value > now
            ? CooldownUntilDate
            : null;

        return new TMyBoost
        {
            Slot = Slot,
            Peer = occupied ? new TPeerChannel { ChannelId = ChannelId } : null,
            // Free slots carry Date = 0 and CooldownUntilDate = null, while keeping Expires > now so
            // TDLib's BoostManager (which drops any slot with expires <= unix_time) keeps the slot.
            Date = occupied ? Date : 0,
            Expires = Expires,
            CooldownUntilDate = cooldown
        };
    }
}

public static class BoostDocumentReader
{
    public static ParsedBoostDocument Parse(BsonDocument doc)
    {
        var rawId = doc.GetValue("_id", BsonNull.Value);
        var id = rawId.IsBsonNull ? string.Empty : rawId.ToString() ?? string.Empty;
        var channelId = GetInt64(doc, "ChannelId");
        var userId = GetInt64(doc, "UserId");
        var slot = GetInt32(doc, "Slot");
        var date = GetTimestamp(doc, "Date");
        var expires = GetTimestamp(doc, "Expires");
        var cooldown = GetNullableTimestamp(doc, "CooldownUntilDate");
        var multiplier = Math.Max(1, GetInt32(doc, "Multiplier", 1));
        var stars = GetNullableInt64(doc, "Stars");
        var gift = GetBool(doc, "Gift");
        var giveaway = GetBool(doc, "Giveaway");
        var unclaimed = GetBool(doc, "Unclaimed");
        var giveawayMsgId = GetNullableInt32(doc, "GiveawayMsgId");
        var usedGiftSlug = GetString(doc, "UsedGiftSlug");
        var source = GetString(doc, "Source");
        var slotOrigin = GetString(doc, "SlotOrigin");
        var isSlot = GetBool(doc, "IsSlot");
        var expiryNotified = GetBool(doc, "ExpiryNotified");
        bool? slugUsed = doc.TryGetValue("SlugUsed", out var su) && !su.IsBsonNull
            ? su.BsonType == BsonType.Boolean ? su.AsBoolean : su.IsNumeric && su.ToInt64() != 0
            : null;
        var creatorUserId = GetInt64(doc, "CreatorUserId");

        return new ParsedBoostDocument(
            rawId,
            id,
            channelId,
            userId,
            slot,
            date,
            expires,
            cooldown,
            multiplier,
            stars,
            gift,
            giveaway,
            unclaimed,
            giveawayMsgId,
            usedGiftSlug,
            source,
            slotOrigin,
            isSlot,
            expiryNotified,
            slugUsed,
            creatorUserId);
    }

    public static long GetInt64(BsonDocument doc, string field, long fallback = 0)
    {
        if (!doc.TryGetValue(field, out var v) || v.IsBsonNull)
        {
            return fallback;
        }

        return v.BsonType switch
        {
            BsonType.Int64 => v.AsInt64,
            BsonType.Int32 => v.AsInt32,
            BsonType.Double => (long)v.AsDouble,
            BsonType.String when long.TryParse(v.AsString, out var parsed) => parsed,
            _ => fallback
        };
    }

    public static long? GetNullableInt64(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var v) || v.IsBsonNull)
        {
            return null;
        }

        return v.BsonType switch
        {
            BsonType.Int64 => v.AsInt64,
            BsonType.Int32 => v.AsInt32,
            BsonType.Double => (long)v.AsDouble,
            _ => null
        };
    }

    public static int GetInt32(BsonDocument doc, string field, int fallback = 0)
    {
        if (!doc.TryGetValue(field, out var v) || v.IsBsonNull)
        {
            return fallback;
        }

        return v.BsonType switch
        {
            BsonType.Int32 => v.AsInt32,
            BsonType.Int64 => (int)Math.Clamp(v.AsInt64, int.MinValue, int.MaxValue),
            BsonType.Double => (int)v.AsDouble,
            _ => fallback
        };
    }

    public static int? GetNullableInt32(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var v) || v.IsBsonNull)
        {
            return null;
        }

        return v.BsonType switch
        {
            BsonType.Int32 => v.AsInt32,
            BsonType.Int64 => (int)Math.Clamp(v.AsInt64, int.MinValue, int.MaxValue),
            BsonType.Double => (int)v.AsDouble,
            _ => null
        };
    }

    public static int GetTimestamp(BsonDocument doc, string field)
    {
        return GetNullableTimestamp(doc, field) ?? 0;
    }

    public static int? GetNullableTimestamp(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var v) || v.IsBsonNull)
        {
            return null;
        }

        return v.BsonType switch
        {
            BsonType.Int32 => v.AsInt32,
            BsonType.Int64 => (int)Math.Clamp(v.AsInt64, int.MinValue, int.MaxValue),
            BsonType.Double => (int)v.AsDouble,
            BsonType.DateTime => (int)new DateTimeOffset(v.ToUniversalTime()).ToUnixTimeSeconds(),
            _ => null
        };
    }

    public static bool GetBool(BsonDocument doc, string field)
    {
        return doc.TryGetValue(field, out var v) && v.IsBoolean && v.AsBoolean;
    }

    public static string? GetString(BsonDocument doc, string field)
    {
        return doc.TryGetValue(field, out var v) && v.IsString ? v.AsString : null;
    }
}
