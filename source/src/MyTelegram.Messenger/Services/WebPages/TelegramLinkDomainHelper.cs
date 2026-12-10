using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace MyTelegram.Messenger.Services.WebPages;

/// <summary>
/// Parsed internal deep link belonging to the server's configured <c>App:JoinChatDomain</c>.
/// </summary>
public sealed class ParsedTelegramLink
{
    public required string CanonicalUrl { get; init; }
    public required string DisplayUrl { get; init; }
    public required string BaseUrl { get; init; }
    public required string ConfiguredHost { get; init; }
    public required string[] Segments { get; init; }
    public required Dictionary<string, string?> Query { get; init; }
    public required string RawQuery { get; init; }
    public string? SubdomainUsername { get; init; }

    public bool HasQueryKey(string key) => Query.ContainsKey(key);

    public string? GetQueryValue(string key) =>
        Query.TryGetValue(key, out var val) ? val : null;
}

/// <summary>
/// Matches and parses internal Telegram deep links strictly against the configured
/// <c>App:JoinChatDomain</c> (defaulting to <c>https://t.me</c> only when unset/blank),
/// without hardcoding a static <c>t.me</c> check when another domain is configured.
/// </summary>
public static partial class TelegramLinkDomainHelper
{
    public static readonly FrozenSet<string> ReservedPathWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "a", "addemoji", "addlist", "addstickers", "addstyle", "addtheme",
        "auction", "auth", "bg", "boost", "c", "call", "confirmphone",
        "contact", "giftcode", "invoice", "joinchat", "k", "login", "m",
        "msg", "newbot", "nft", "oauth", "proxy", "s", "setlanguage",
        "share", "socks", "web", "www", "z"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static string GetBaseUrl(string? joinChatDomain) =>
        TelegramDeepLinkHelper.NormalizeBaseUrl(joinChatDomain);

    public static string GetMeUrlPrefix(string? joinChatDomain) =>
        TelegramDeepLinkHelper.GetMeUrlPrefix(joinChatDomain);

    public static bool TryGetConfiguredUri(string? joinChatDomain, out Uri configuredUri)
    {
        var baseUrl = GetBaseUrl(joinChatDomain);
        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsed) && !string.IsNullOrWhiteSpace(parsed.Host))
        {
            configuredUri = parsed;
            return true;
        }

        configuredUri = new Uri(TelegramDeepLinkHelper.DefaultBaseUrl);
        return true;
    }

    /// <summary>
    /// Returns true if <paramref name="url"/> targets the configured <paramref name="joinChatDomain"/>
    /// (exact host or <c>&lt;username&gt;.&lt;configured_host&gt;</c> subdomain).
    /// </summary>
    public static bool IsInternalLink(string? url, string? joinChatDomain) =>
        TryParseInternalLink(url, joinChatDomain, out _);

    /// <summary>
    /// Parses <paramref name="url"/> as an internal deep link under <paramref name="joinChatDomain"/>.
    /// </summary>
    public static bool TryParseInternalLink(string? url, string? joinChatDomain, out ParsedTelegramLink parsed)
    {
        parsed = null!;
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        TryGetConfiguredUri(joinChatDomain, out var configuredUri);
        var configuredHost = configuredUri.Host.ToLowerInvariant();
        var incomingHost = uri.Host.ToLowerInvariant();

        if (!configuredUri.IsDefaultPort && uri.Port != configuredUri.Port)
        {
            return false;
        }

        string? subdomainUsername = null;
        if (!string.Equals(incomingHost, configuredHost, StringComparison.Ordinal))
        {
            var suffix = $".{configuredHost}";
            if (!incomingHost.EndsWith(suffix, StringComparison.Ordinal))
            {
                return false;
            }

            var prefix = incomingHost[..^suffix.Length];
            if (prefix.Contains('.') ||
                ReservedPathWords.Contains(prefix) ||
                !SubdomainUsernameRegex().IsMatch(prefix))
            {
                return false;
            }

            subdomainUsername = prefix;
        }

        // Handle optional base path if JoinChatDomain was configured with a path prefix.
        var configuredBasePath = configuredUri.AbsolutePath.Trim('/');
        var rawPath = uri.AbsolutePath;
        var relativePath = rawPath.Trim('/');
        if (!string.IsNullOrEmpty(configuredBasePath))
        {
            if (string.Equals(relativePath, configuredBasePath, StringComparison.OrdinalIgnoreCase))
            {
                relativePath = string.Empty;
            }
            else if (relativePath.StartsWith(configuredBasePath + "/", StringComparison.OrdinalIgnoreCase))
            {
                relativePath = relativePath[(configuredBasePath.Length + 1)..];
            }
            else if (subdomainUsername == null)
            {
                return false;
            }
        }

        var pathSegments = string.IsNullOrEmpty(relativePath)
            ? []
            : relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(DecodeSegmentSafe)
                .ToArray();

        string[] segments;
        if (subdomainUsername != null)
        {
            segments = new string[pathSegments.Length + 1];
            segments[0] = subdomainUsername;
            Array.Copy(pathSegments, 0, segments, 1, pathSegments.Length);
        }
        else
        {
            segments = pathSegments;
        }

        var rawQuery = uri.Query; // includes leading '?' if non-empty
        var query = ParseQueryString(rawQuery);
        var baseUrl = GetBaseUrl(joinChatDomain);

        // Preserve canonical URL using the configured base URL + path + query (without fragment).
        var canonicalPath = segments.Length == 0
            ? string.Empty
            : "/" + string.Join("/", segments.Select(EncodePathSegmentPreservingTelegramChars));
        var canonicalUrl = $"{baseUrl}{canonicalPath}{rawQuery}";
        var displayUrl = WebPageScraperService.FormatDisplayUrl(canonicalUrl);

        parsed = new ParsedTelegramLink
        {
            CanonicalUrl = canonicalUrl,
            DisplayUrl = displayUrl,
            BaseUrl = baseUrl,
            ConfiguredHost = configuredHost,
            Segments = segments,
            Query = query,
            RawQuery = rawQuery,
            SubdomainUsername = subdomainUsername
        };
        return true;
    }

    /// <summary>
    /// Finds a schemeless URL referencing the configured <paramref name="joinChatDomain"/> host
    /// (for example <c>chat.testgram.local/mychannel</c> when <c>.local</c> is not in IANA TLDs).
    /// </summary>
    public static (int Offset, string RawUrl)? TryFindConfiguredHostCandidate(string text, string? joinChatDomain)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        TryGetConfiguredUri(joinChatDomain, out var configuredUri);
        var hostPattern = Regex.Escape(configuredUri.Host);
        var portPattern = configuredUri.IsDefaultPort ? @"(?::\d{1,5})?" : $":{configuredUri.Port}";
        var regex = new Regex(
            $@"(?<![\w@.\-/])(?:https?://)?(?:[A-Za-z][A-Za-z0-9_]{{3,31}}\.)?{hostPattern}{portPattern}/[^\s<>""]+",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        var match = regex.Match(text);
        if (!match.Success)
        {
            return null;
        }

        var raw = match.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}');
        return string.IsNullOrEmpty(raw) ? null : (match.Index, raw);
    }

    private static string DecodeSegmentSafe(string segment)
    {
        try
        {
            return Uri.UnescapeDataString(segment);
        }
        catch
        {
            return segment;
        }
    }

    private static string EncodePathSegmentPreservingTelegramChars(string segment)
    {
        // Keep Telegram deep-link path characters (+, $, ~, -, _, .) readable while escaping unsafe chars.
        var escaped = Uri.EscapeDataString(segment);
        return escaped
            .Replace("%2B", "+", StringComparison.OrdinalIgnoreCase)
            .Replace("%24", "$", StringComparison.OrdinalIgnoreCase)
            .Replace("%7E", "~", StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string?> ParseQueryString(string rawQuery)
    {
        var dict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(rawQuery))
        {
            return dict;
        }

        var q = rawQuery.StartsWith('?') ? rawQuery[1..] : rawQuery;
        if (string.IsNullOrEmpty(q))
        {
            return dict;
        }

        foreach (var pair in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq < 0)
            {
                var key = DecodeQueryPart(pair);
                if (!string.IsNullOrEmpty(key) && !dict.ContainsKey(key))
                {
                    dict[key] = string.Empty;
                }
            }
            else
            {
                var key = DecodeQueryPart(pair[..eq]);
                var val = DecodeQueryPart(pair[(eq + 1)..]);
                if (!string.IsNullOrEmpty(key) && !dict.ContainsKey(key))
                {
                    dict[key] = val;
                }
            }
        }

        return dict;
    }

    private static string DecodeQueryPart(string part)
    {
        try
        {
            return Uri.UnescapeDataString(part.Replace('+', ' '));
        }
        catch
        {
            return part;
        }
    }

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]{3,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex SubdomainUsernameRegex();
}
