using System.Text.RegularExpressions;

namespace MyTelegram.ApiApps;

public static class ApiAppConsts
{
    public const string CollectionName = "api_apps";
    public const string CounterId = "api_app_id";
    public const long InitialAllocatedApiId = 10_000_000;
    public const string AuthorizationSettingsCollectionName = "account_authorization_settings";
    public const int DefaultAuthorizationTtlDays = 180;
    public const int MinAuthorizationTtlDays = 1;
    public const int MaxAuthorizationTtlDays = 366;

    public const string CommandResultKeyPrefix = "myportal:cmd:";
    public const string CommandResultChannelPrefix = "myportal:cmd:done:";
}

public sealed record ApiAppSummary(
    int ApiId,
    string ApiHash,
    long OwnerUserId,
    string Title,
    string ShortName,
    string Platform,
    bool IsOfficial,
    bool CanSignUp,
    bool IsPublishedFlood,
    bool IsRevoked);

public sealed record OfficialApiAppSeed(
    int ApiId,
    string ApiHash,
    string Title,
    string ShortName,
    string Platform,
    bool CanSignUp = true,
    bool IsPublishedFlood = false);

/// <summary>
/// Built-in official Testgram and Telegram client applications that must exist in <c>api_apps</c>
/// so official mobile, desktop, and web clients continue to authenticate and register accounts.
/// </summary>
public static class OfficialApiAppsCatalog
{
    public static readonly IReadOnlyList<OfficialApiAppSeed> DefaultApps =
    [
        new(4, "014b35b6184100b085b0d0572f9b5103", "Testgram Android", "testgram android", "android"),
        new(17349, "344583e45741c457fe1862106095a5eb", "Testgram Desktop", "testgram desktop", "desktop"),
        new(2040, "b18441a1ff607e10a989891a5462e627", "Telegram Desktop", "tdesktop", "desktop"),
        new(6, "eb06d4abfb49dc3eeb1aeb98ae0f581e", "Telegram Android", "tgandroid", "android"),
        new(1, "b6b154c3707471f5339bd661645ed3d6", "Telegram iOS", "tgios legacy", "ios"),
        new(8, "7245de8e747a0d6fbe11f7cc14fcc0bb", "Telegram iOS", "tgios", "ios"),
        new(2834, "68875f756c9b437a8b916ca3de215815", "Telegram macOS", "tgmacos", "desktop"),
        new(1025907, "452b0359b988148995f22ff0f4229750", "Telegram WebK", "tgwebk", "web"),
        new(2496, "8da85b0d5bfe62527e5b244c209159c3", "Telegram WebA", "tgweba", "web"),
        new(21724, "3e0cb5efcd52300aec5994fdfc5bdc16", "Telegram X", "tgx android", "android"),
        new(611335, "d524b414d21f4d37f08684c1df41ac9c", "Unigram", "unigram", "desktop"),
    ];
}

/// <summary>
/// Shared validation rules matching <c>my.telegram.org</c>'s <c>my-telegram.js</c> and server rules.
/// </summary>
public static partial class ApiAppValidator
{
    public static readonly IReadOnlySet<string> AllowedPlatforms = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "android", "ios", "desktop", "web", "bot", "other"
    };

    public static string NormalizePlatform(string? platform)
    {
        var p = (platform ?? string.Empty).Trim().ToLowerInvariant();
        return AllowedPlatforms.Contains(p) ? p : "other";
    }

    public static string NormalizeShortName(string? shortName)
    {
        var trimmed = (shortName ?? string.Empty).Trim();
        return MultiSpaceRegex().Replace(trimmed, " ").ToLowerInvariant();
    }

    public static string? ValidateTitle(string? title)
    {
        var v = (title ?? string.Empty).Trim();
        if (v.Length < 5)
        {
            return "At least 5 characters";
        }

        if (v.Length > 255)
        {
            return "Up to 255 characters";
        }

        if (ContainsForbiddenWord(v))
        {
            return "Can\u2019t contain the word \u201cTelegram\u201d";
        }

        return null;
    }

    public static string? ValidateShortName(string? shortName)
    {
        var v = shortName ?? string.Empty;
        if (ContainsForbiddenWord(v))
        {
            return "Can\u2019t contain the word \u201cTelegram\u201d";
        }

        if (!ShortNameRegex().IsMatch(v) || v.Trim().Length < 5)
        {
            return "5\u201332 characters: latin letters, digits and spaces";
        }

        return null;
    }

    public static string? ValidateUrl(string? url)
    {
        var v = (url ?? string.Empty).Trim();
        if (v.Length == 0 || string.Equals(v, "https://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (v.Any(char.IsWhiteSpace))
        {
            return "No spaces in the address";
        }

        if (v.Length > 2048)
        {
            return "Up to 2048 characters";
        }

        if (!v.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return "Starts with https://";
        }

        if (!Uri.TryCreate(v, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
        {
            return "Not a valid address";
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return "No login or password in the address";
        }

        var host = uri.Host.TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(host))
        {
            return "Add a domain, e.g. example.com";
        }

        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
        {
            return "Use a domain name, not an IP address";
        }

        var labels = host.Split('.');
        if (labels.Length < 2)
        {
            return "Add a domain, e.g. example.com";
        }

        if (host.Length > 253)
        {
            return "Domain is too long";
        }

        if (labels.Any(l => !DomainLabelRegex().IsMatch(l)))
        {
            return "Check the domain name";
        }

        var tld = labels[^1];
        if (!TldRegex().IsMatch(tld))
        {
            return "Check the domain ending";
        }

        return null;
    }

    public static string? ValidateDescription(string? description)
    {
        var v = description ?? string.Empty;
        return v.Length > 512 ? "Up to 512 characters" : null;
    }

    public static string? ValidateWnsPackageSid(string? sid)
    {
        var v = (sid ?? string.Empty).Trim();
        if (!v.StartsWith("ms-app://S-1-15-2-", StringComparison.OrdinalIgnoreCase))
        {
            return "Starts with ms-app://S-1-15-2-";
        }

        var parts = v["ms-app://S-1-15-2-".Length..].Split('-');
        if (parts.Any(p => p.Length == 0 || !p.All(char.IsAsciiDigit)))
        {
            return "Numbers separated by \"-\" after the prefix";
        }

        if (parts.Any(p => p.Length > 10))
        {
            return "Each number has at most 10 digits";
        }

        if (parts.Length != 7)
        {
            return $"Needs 7 numbers after ms-app://S-1-15-2- (has {parts.Length})";
        }

        return null;
    }

    public static string? ValidateWnsClientSecret(string? secret)
    {
        var v = (secret ?? string.Empty).Trim();
        if (v.Length == 0)
        {
            return "Required";
        }

        if (v.Length < 8 || v.Length > 128 || v.Any(c => c < 0x21 || c > 0x7e))
        {
            return "Use 8\u2013128 printable ASCII characters";
        }

        return null;
    }

    private static bool ContainsForbiddenWord(string value)
    {
        var collapsed = WhitespaceRegex().Replace(value, string.Empty);
        return collapsed.Contains("telegram", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^[A-Za-z0-9 ]{5,32}$")]
    private static partial Regex ShortNameRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$")]
    private static partial Regex DomainLabelRegex();

    [GeneratedRegex(@"^([a-z]{2,63}|xn--[a-z0-9-]{1,59})$")]
    private static partial Regex TldRegex();
}
