using System.Security.Cryptography;
using MongoDB.Bson;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.Premium;

namespace MyTelegram.Messenger.Services.Giveaways;

/// <summary>
/// Normalized, BSON-type-safe view of a document in the <c>giveaways</c> collection.
/// Handles both <c>ObjectId</c> rows created by <c>@PremiumBot</c> prepaid flows and string-keyed
/// rows created by direct card / store checkout flows.
/// See https://corefork.telegram.org/api/giveaways
/// </summary>
public sealed record ParsedGiveawayDocument(
    BsonValue RawId,
    string GiveawayKey,
    long GiveawayId,
    long ChannelId,
    int MsgId,
    int LaunchActionMsgId,
    int ResultsMsgId,
    long MessageRandomId,
    long PurposeRandomId,
    string Type,
    string Status,
    int Winners,
    int Months,
    long Stars,
    long PerUserStars,
    int Boosts,
    int StartDate,
    int UntilDate,
    int FinishedAt,
    bool OnlyNewSubscribers,
    bool WinnersAreVisible,
    bool Refunded,
    string? PrizeDescription,
    List<long> AdditionalChannels,
    List<string> CountriesIso2,
    List<long> WinnersList,
    int UnclaimedCount,
    long CreatedBy,
    long PurchasedBy,
    string? Currency,
    long Amount)
{
    public bool IsStars => string.Equals(Type, "stars", StringComparison.OrdinalIgnoreCase);

    /// <summary>Account that receives unclaimed Stars refunds or unclaimed Premium gift codes.</summary>
    public long RefundOwnerUserId => PurchasedBy > 0 ? PurchasedBy : CreatedBy;
}

public static class GiveawayDocumentReader
{
    public const string GiveawaysCollectionName = "giveaways";
    public const string GiftCodesCollectionName = "premium_gift_codes";

    private const string SlugAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    public static ParsedGiveawayDocument Parse(BsonDocument doc)
    {
        var rawId = doc.GetValue("_id", BsonNull.Value);
        var giveawayKey = rawId.IsBsonNull ? string.Empty : rawId.ToString() ?? string.Empty;
        var type = GetString(doc, "Type") ?? "premium";
        var winners = GetInt32(doc, "Winners", 1);
        var stars = GetInt64(doc, "Stars");
        var storedPerUserStars = GetInt64(doc, "PerUserStars");
        var perUserStars = string.Equals(type, "stars", StringComparison.OrdinalIgnoreCase)
            ? ComputePerUserStars(stars, winners, storedPerUserStars)
            : 0;

        var messageRandomId = GetInt64(doc, "MessageRandomId");
        var purposeRandomId = GetInt64(doc, "PurposeRandomId");
        if (purposeRandomId == 0)
        {
            purposeRandomId = GetInt64(doc, "RandomId");
        }
        if (messageRandomId == 0)
        {
            messageRandomId = purposeRandomId;
        }

        var startDate = GetTimestamp(doc, "StartDate");
        if (startDate == 0)
        {
            startDate = GetTimestamp(doc, "CreatedAt");
        }

        var boosts = GetInt32(doc, "Boosts");
        if (boosts <= 0 && string.Equals(type, "stars", StringComparison.OrdinalIgnoreCase))
        {
            boosts = StarsCatalog.FindGiveaway(stars)?.YearlyBoosts ?? 0;
        }

        var countries = GetStringList(doc, "CountriesIso2");
        if (countries.Count == 0)
        {
            countries = GetStringList(doc, "Countries");
        }

        var winnersList = GetInt64List(doc, "WinnerUserIds");
        if (winnersList.Count == 0)
        {
            winnersList = GetInt64List(doc, "WinnersList");
        }

        return new ParsedGiveawayDocument(
            RawId: rawId,
            GiveawayKey: giveawayKey,
            GiveawayId: GetInt64(doc, "GiveawayId"),
            ChannelId: GetInt64(doc, "ChannelId"),
            MsgId: GetInt32(doc, "MsgId"),
            LaunchActionMsgId: GetInt32(doc, "LaunchActionMsgId"),
            ResultsMsgId: GetInt32(doc, "ResultsMsgId"),
            MessageRandomId: messageRandomId,
            PurposeRandomId: purposeRandomId,
            Type: type,
            Status: GetString(doc, "Status") ?? "active",
            Winners: winners,
            Months: GetInt32(doc, "Months", 3),
            Stars: stars,
            PerUserStars: perUserStars,
            Boosts: boosts,
            StartDate: startDate,
            UntilDate: GetTimestamp(doc, "UntilDate"),
            FinishedAt: GetTimestamp(doc, "FinishedAt"),
            OnlyNewSubscribers: GetBool(doc, "OnlyNewSubscribers"),
            WinnersAreVisible: GetBool(doc, "WinnersAreVisible"),
            Refunded: GetBool(doc, "Refunded"),
            PrizeDescription: GetNullableNonEmptyString(doc, "PrizeDescription"),
            AdditionalChannels: GetInt64List(doc, "AdditionalChannels"),
            CountriesIso2: countries,
            WinnersList: winnersList,
            UnclaimedCount: GetInt32(doc, "UnclaimedCount"),
            CreatedBy: GetInt64(doc, "CreatedBy"),
            PurchasedBy: GetInt64(doc, "PurchasedBy"),
            Currency: GetNullableNonEmptyString(doc, "Currency"),
            Amount: GetInt64(doc, "Amount"));
    }

    public static long ComputePerUserStars(long totalStars, int winnersCount, long storedPerUserStars = 0)
    {
        if (storedPerUserStars > 0)
        {
            return storedPerUserStars;
        }

        if (totalStars <= 0 || winnersCount <= 0)
        {
            return 0;
        }

        var offer = StarsCatalog.FindGiveaway(totalStars);
        if (offer != null)
        {
            foreach (var option in offer.Winners)
            {
                if (option.Users == winnersCount && option.PerUserStars > 0)
                {
                    return option.PerUserStars;
                }
            }
        }

        return (totalStars + winnersCount - 1) / winnersCount;
    }

    public static int ResolveGiftCodeDays(BsonDocument codeDoc)
    {
        var days = GetInt32(codeDoc, "Days");
        if (days > 0)
        {
            return days;
        }

        var months = Math.Max(1, GetInt32(codeDoc, "Months", 1));
        return PremiumDuration.DaysFromMonths(months);
    }

    public static string GenerateGiftSlug(int length = 20)
    {
        Span<char> chars = stackalloc char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = SlugAlphabet[RandomNumberGenerator.GetInt32(SlugAlphabet.Length)];
        }

        return new string(chars);
    }

    /// <summary>
    /// Prefix-aware ISO2 country lookup for a phone number (e.g. +7 7.. -> KZ, +7 9.. -> RU, +1 403.. -> CA).
    /// Matches <see cref="PurchasePricing.CountryFor"/>.
    /// </summary>
    public static string? ResolveCountryIso2(ICountryHelper countryHelper, string? phoneNumber)
    {
        if (string.IsNullOrWhiteSpace(phoneNumber))
        {
            return null;
        }

        var digits = new string(phoneNumber.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length == 0)
        {
            return null;
        }

        var code = countryHelper.GetCountryCodeByPhoneNumber(digits);
        if (string.IsNullOrEmpty(code))
        {
            return null;
        }

        var national = digits[code.Length..];
        string? fallback = null;
        string? best = null;
        var bestLength = -1;
        foreach (var country in countryHelper.GetAllCountryList())
        {
            foreach (var item in country.CountryCodes.Where(c => c.CountryCode == code))
            {
                if (item.Prefixes is not { Count: > 0 } prefixes)
                {
                    fallback ??= country.Iso2;
                    continue;
                }

                foreach (var prefix in prefixes.Where(p => national.StartsWith(p, StringComparison.Ordinal) && p.Length > bestLength))
                {
                    best = country.Iso2;
                    bestLength = prefix.Length;
                }
            }
        }

        return (best ?? fallback)?.ToUpperInvariant();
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
            BsonType.String when long.TryParse(v.AsString, out var parsed) => parsed,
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
            BsonType.String when int.TryParse(v.AsString, out var parsed) => parsed,
            _ => fallback
        };
    }

    public static int GetTimestamp(BsonDocument doc, string field, int fallback = 0)
    {
        if (!doc.TryGetValue(field, out var v) || v.IsBsonNull)
        {
            return fallback;
        }

        return v.BsonType switch
        {
            BsonType.Int32 => v.AsInt32,
            BsonType.Int64 => (int)Math.Clamp(v.AsInt64, 0, int.MaxValue),
            BsonType.Double => (int)Math.Clamp(v.AsDouble, 0, int.MaxValue),
            BsonType.DateTime => (int)Math.Clamp(new DateTimeOffset(v.ToUniversalTime()).ToUnixTimeSeconds(), 0, int.MaxValue),
            _ => fallback
        };
    }

    public static bool GetBool(BsonDocument doc, string field, bool fallback = false)
    {
        if (!doc.TryGetValue(field, out var v) || v.IsBsonNull)
        {
            return fallback;
        }

        return v.BsonType switch
        {
            BsonType.Boolean => v.AsBoolean,
            BsonType.Int32 => v.AsInt32 != 0,
            BsonType.Int64 => v.AsInt64 != 0,
            _ => fallback
        };
    }

    public static string? GetString(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var v) || v.IsBsonNull)
        {
            return null;
        }

        return v.BsonType == BsonType.String ? v.AsString : v.ToString();
    }

    public static string? GetNullableNonEmptyString(BsonDocument doc, string field)
    {
        var value = GetString(doc, field);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    public static List<long> GetInt64List(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var v) || !v.IsBsonArray)
        {
            return [];
        }

        var result = new List<long>();
        foreach (var item in v.AsBsonArray)
        {
            if (item.IsNumeric)
            {
                result.Add(item.ToInt64());
            }
        }

        return result;
    }

    public static List<string> GetStringList(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var v) || !v.IsBsonArray)
        {
            return [];
        }

        var result = new List<string>();
        foreach (var item in v.AsBsonArray)
        {
            if (item.BsonType == BsonType.String && !string.IsNullOrWhiteSpace(item.AsString))
            {
                result.Add(item.AsString.ToUpperInvariant());
            }
        }

        return result;
    }
}
