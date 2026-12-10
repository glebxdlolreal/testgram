using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Photo;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.Entities;
using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Messenger.Services.PaidMedia;
using MyTelegram.Messenger.Services.VideoProcessing;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Processing;

namespace MyTelegram.Messenger.Services.WebPages;

/// <summary>
/// Scrapes webpage metadata (OpenGraph, Twitter Cards, standard HTML), downloads and registers
/// preview photos, builds Instant View <see cref="TPage"/> blocks, and caches results in MongoDB.
/// </summary>
public interface IWebPageScraperService
{
    /// <summary>
    /// Resolves a webpage preview for <paramref name="url"/>, consulting the MongoDB cache first.
    /// Returns <see cref="TWebPageNotModified"/> when <paramref name="hash"/> is non-zero and matches
    /// the current preview hash; returns <c>null</c> when scraping is disabled, the URL is invalid or
    /// blocked by SSRF policy, or no preview metadata could be produced.
    /// </summary>
    Task<MyTelegram.Schema.IWebPage?> GetWebPageAsync(string url, int hash = 0, long userId = 0,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Extracts the first previewable HTTP/HTTPS URL from <paramref name="message"/> and optional
    /// <paramref name="entities"/>, returning a normalized absolute URL or <c>null</c> if none exists.
    /// </summary>
    string? ExtractFirstUrl(string? message, IList<IMessageEntity>? entities = null);

    /// <summary>
    /// Validates and normalizes <paramref name="rawUrl"/> into an absolute HTTP/HTTPS URL,
    /// returning <c>null</c> if it is not a valid previewable web URL.
    /// </summary>
    string? NormalizeUrl(string? rawUrl);
}

/// <summary>
/// SSRF guard validating URL schemes, hostnames, and resolved IP addresses (IPv4, IPv6, IPv4-mapped IPv6,
/// NAT64, 6to4, Teredo, loopback, private, link-local, multicast, unspecified, and reserved ranges).
/// </summary>
public static class WebPageSsrfGuard
{
    public static bool TryValidateUri(string? rawUrl, bool allowPrivateIps, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return false;
        }

        var trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(parsed.Host) || !string.IsNullOrEmpty(parsed.UserInfo))
        {
            return false;
        }

        if (!allowPrivateIps && IsBlockedHostname(parsed.Host))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    public static bool IsBlockedHostname(string host)
    {
        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(normalized))
        {
            return true;
        }

        return normalized == "localhost"
               || normalized.EndsWith(".localhost", StringComparison.Ordinal)
               || normalized.EndsWith(".local", StringComparison.Ordinal)
               || normalized.EndsWith(".internal", StringComparison.Ordinal)
               || normalized.EndsWith(".home.arpa", StringComparison.Ordinal);
    }

    public static bool IsBlockedIpAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            if (!address.TryWriteBytes(b, out var written) || written != 4)
            {
                return true;
            }

            return IsBlockedIPv4Bytes(b);
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            Span<byte> b = stackalloc byte[16];
            if (!address.TryWriteBytes(b, out var written) || written != 16)
            {
                return true;
            }

            return IsBlockedIPv6Bytes(b);
        }

        return true;
    }

    private static bool IsBlockedIPv4Bytes(ReadOnlySpan<byte> b)
    {
        var b0 = b[0];
        var b1 = b[1];
        var b2 = b[2];

        // 0.0.0.0/8 (unspecified / "this" network)
        if (b0 == 0) return true;
        // 10.0.0.0/8 (RFC 1918 private)
        if (b0 == 10) return true;
        // 100.64.0.0/10 (RFC 6598 CGNAT / shared address space)
        if (b0 == 100 && (b1 & 0xC0) == 64) return true;
        // 127.0.0.0/8 (loopback)
        if (b0 == 127) return true;
        // 169.254.0.0/16 (link-local, cloud metadata 169.254.169.254)
        if (b0 == 169 && b1 == 254) return true;
        // 172.16.0.0/12 (RFC 1918 private)
        if (b0 == 172 && (b1 & 0xF0) == 16) return true;
        // 192.0.0.0/24 (IETF protocol assignments)
        if (b0 == 192 && b1 == 0 && b2 == 0) return true;
        // 192.0.2.0/24 (TEST-NET-1)
        if (b0 == 192 && b1 == 0 && b2 == 2) return true;
        // 192.88.99.0/24 (6to4 relay anycast)
        if (b0 == 192 && b1 == 88 && b2 == 99) return true;
        // 192.168.0.0/16 (RFC 1918 private)
        if (b0 == 192 && b1 == 168) return true;
        // 198.18.0.0/15 (benchmarking)
        if (b0 == 198 && (b1 & 0xFE) == 18) return true;
        // 198.51.100.0/24 (TEST-NET-2)
        if (b0 == 198 && b1 == 51 && b2 == 100) return true;
        // 203.0.113.0/24 (TEST-NET-3)
        if (b0 == 203 && b1 == 0 && b2 == 113) return true;
        // 224.0.0.0/4 (multicast) and 240.0.0.0/4 (reserved + broadcast 255.255.255.255)
        if (b0 >= 224) return true;

        return false;
    }

    private static bool IsBlockedIPv6Bytes(ReadOnlySpan<byte> b)
    {
        // Check all-zero (::/128), loopback (::1/128), deprecated IPv4-compatible (::/96)
        var first12Zero = true;
        for (var i = 0; i < 12; i++)
        {
            if (b[i] != 0)
            {
                first12Zero = false;
                break;
            }
        }

        if (first12Zero)
        {
            return true;
        }

        // ::ffff:0:0/96 (IPv4-mapped) and ::ffff:0:0:0/96 (IPv4-translated)
        var first8Zero = true;
        for (var i = 0; i < 8; i++)
        {
            if (b[i] != 0)
            {
                first8Zero = false;
                break;
            }
        }

        if (first8Zero)
        {
            if (b[8] == 0 && b[9] == 0 && b[10] == 0xFF && b[11] == 0xFF)
            {
                return IsBlockedIPv4Bytes(b.Slice(12, 4));
            }

            if (b[8] == 0xFF && b[9] == 0xFF && b[10] == 0 && b[11] == 0)
            {
                return IsBlockedIPv4Bytes(b.Slice(12, 4));
            }
        }

        // 64:ff9b::/96 (NAT64 well-known prefix) — check embedded IPv4
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B)
        {
            // 64:ff9b:1::/48 (NAT64 local-use)
            if (b[4] == 0x00 && b[5] == 0x01)
            {
                return true;
            }

            var midZero = true;
            for (var i = 4; i < 12; i++)
            {
                if (b[i] != 0)
                {
                    midZero = false;
                    break;
                }
            }

            if (midZero)
            {
                return IsBlockedIPv4Bytes(b.Slice(12, 4));
            }
        }

        // 100::/64 (RFC 6666 discard-only)
        if (b[0] == 0x01 && b[1] == 0x00 && b[2] == 0 && b[3] == 0 &&
            b[4] == 0 && b[5] == 0 && b[6] == 0 && b[7] == 0)
        {
            return true;
        }

        // 2001::/32 (Teredo), 2001:2::/48 (benchmarking), 2001:10::/28 & 2001:20::/28 (ORCHID), 2001:db8::/32 (doc)
        if (b[0] == 0x20 && b[1] == 0x01)
        {
            if (b[2] == 0x00 && b[3] == 0x00) return true; // Teredo
            if (b[2] == 0x00 && b[3] == 0x02 && b[4] == 0 && b[5] == 0) return true; // Benchmarking
            if (b[2] == 0x00 && (b[3] & 0xF0) is 0x10 or 0x20) return true; // ORCHID / ORCHIDv2
            if (b[2] == 0x0D && b[3] == 0xB8) return true; // Documentation
        }

        // 2002::/16 (6to4) — check embedded IPv4 in bytes 2..5
        if (b[0] == 0x20 && b[1] == 0x02)
        {
            if (IsBlockedIPv4Bytes(b.Slice(2, 4)))
            {
                return true;
            }
        }

        // fc00::/7 (Unique Local Address / private)
        if ((b[0] & 0xFE) == 0xFC) return true;
        // fe80::/10 (link-local)
        if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return true;
        // fec0::/10 (deprecated site-local)
        if (b[0] == 0xFE && (b[1] & 0xC0) == 0xC0) return true;
        // ff00::/8 (multicast)
        if (b[0] == 0xFF) return true;

        return false;
    }
}

/// <inheritdoc />
public sealed partial class WebPageScraperService : IWebPageScraperService, ITransientDependency
{
    public const string CollectionName = "web_pages";

    private const int MaxTitleLength = 512;
    private const int MaxDescriptionLength = 1024;
    private const int MaxSiteNameLength = 128;
    private const int MaxAuthorLength = 128;
    private const int MaxPageBlocks = 200;
    private const int MaxListItems = 100;

    private static readonly (string Type, int MaxSide, int Quality)[] PhotoSizeSpecs =
    [
        ("m", 320, 82),
        ("x", 800, 85),
        ("y", 1280, 87)
    ];

    private static readonly HttpClient SharedPublicHttpClient = CreatePinnedHttpClient(allowPrivateIps: false);
    private static readonly HttpClient SharedPrivateAllowedHttpClient = CreatePinnedHttpClient(allowPrivateIps: true);
    private static int _indexInitialized;

    private readonly IMongoDatabase? _mongoDatabase;
    private readonly IOptionsMonitor<WebPageOptions> _options;
    private readonly ILogger<WebPageScraperService> _logger;
    private readonly IStoredFileStorage? _storedFileStorage;
    private readonly IFileReferenceHelper? _fileReferenceHelper;
    private readonly ICommandBus? _commandBus;
    private readonly ITelegramLinkWebPageResolver? _telegramLinkResolver;
    private readonly HttpClient? _injectedHttpClient;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _dnsResolver;

    public WebPageScraperService(
        IMongoDatabase mongoDatabase,
        IOptionsMonitor<WebPageOptions> options,
        ILogger<WebPageScraperService> logger,
        IStoredFileStorage? storedFileStorage = null,
        IFileReferenceHelper? fileReferenceHelper = null,
        ICommandBus? commandBus = null,
        ITelegramLinkWebPageResolver? telegramLinkResolver = null)
        : this(mongoDatabase, options, logger, storedFileStorage, fileReferenceHelper, commandBus,
            httpMessageHandler: null, dnsResolver: null, telegramLinkResolver: telegramLinkResolver)
    {
    }

    internal WebPageScraperService(
        IMongoDatabase? mongoDatabase,
        IOptionsMonitor<WebPageOptions> options,
        ILogger<WebPageScraperService> logger,
        IStoredFileStorage? storedFileStorage,
        IFileReferenceHelper? fileReferenceHelper,
        ICommandBus? commandBus,
        HttpMessageHandler? httpMessageHandler,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver,
        ITelegramLinkWebPageResolver? telegramLinkResolver = null)
    {
        _mongoDatabase = mongoDatabase;
        _options = options;
        _logger = logger;
        _storedFileStorage = storedFileStorage;
        _fileReferenceHelper = fileReferenceHelper;
        _commandBus = commandBus;
        _telegramLinkResolver = telegramLinkResolver;
        _dnsResolver = dnsResolver ?? Dns.GetHostAddressesAsync;

        if (httpMessageHandler != null)
        {
            _injectedHttpClient = new HttpClient(httpMessageHandler, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        }
    }

    public string? NormalizeUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return null;
        }

        var trimmed = rawUrl.Trim();
        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            // Refuse other explicit schemes like tg:, mailto:, javascript:, data:
            var colon = trimmed.IndexOf(':');
            if (colon > 0)
            {
                var beforeColon = trimmed[..colon];
                if (!beforeColon.Contains('.') && !beforeColon.Contains('/'))
                {
                    return null;
                }
            }

            trimmed = $"https://{trimmed}";
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        return uri.AbsoluteUri;
    }

    public string? ExtractFirstUrl(string? message, IList<IMessageEntity>? entities = null)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        var candidates = new List<(int Offset, string RawUrl)>();

        if (entities is { Count: > 0 })
        {
            foreach (var entity in entities)
            {
                if (entity is TMessageEntityTextUrl textUrl && !string.IsNullOrWhiteSpace(textUrl.Url))
                {
                    candidates.Add((entity.Offset, textUrl.Url));
                }
                else if (entity is TMessageEntityUrl &&
                         entity.Offset >= 0 &&
                         entity.Length > 0 &&
                         entity.Offset <= message.Length - entity.Length)
                {
                    candidates.Add((entity.Offset, message.Substring(entity.Offset, entity.Length)));
                }
            }
        }

        var detected = MessageEntityDetector.Detect(message, entities as IReadOnlyList<IMessageEntity> ?? entities?.ToList());
        foreach (var entity in detected)
        {
            if (entity is TMessageEntityUrl &&
                entity.Offset >= 0 &&
                entity.Length > 0 &&
                entity.Offset <= message.Length - entity.Length)
            {
                candidates.Add((entity.Offset, message.Substring(entity.Offset, entity.Length)));
            }
        }

        var configuredHostCandidate = _telegramLinkResolver?.TryFindConfiguredDomainUrl(message);
        if (configuredHostCandidate != null)
        {
            candidates.Add(configuredHostCandidate.Value);
        }

        candidates.Sort((a, b) => a.Offset.CompareTo(b.Offset));

        foreach (var (_, raw) in candidates)
        {
            var normalized = NormalizeUrl(raw);
            if (normalized != null)
            {
                return normalized;
            }
        }

        return null;
    }

    public async Task<MyTelegram.Schema.IWebPage?> GetWebPageAsync(string url, int hash = 0, long userId = 0,
        CancellationToken cancellationToken = default)
    {
        var config = _options.CurrentValue;
        if (!config.Enabled)
        {
            return null;
        }

        var normalizedUrl = NormalizeUrl(url);
        if (normalizedUrl == null)
        {
            return null;
        }

        // Internal links targeting the configured App:JoinChatDomain are exclusively resolved
        // against local services/MongoDB (before SSRF checks, so custom .local/LAN domains work
        // without AllowPrivateIps and missing local entities never leak to external HTTP scraping).
        if (_telegramLinkResolver != null && _telegramLinkResolver.IsInternalTelegramLink(normalizedUrl))
        {
            return await _telegramLinkResolver.ResolveAsync(normalizedUrl, hash, userId, cancellationToken);
        }

        if (!WebPageSsrfGuard.TryValidateUri(normalizedUrl, config.AllowPrivateIps, out var initialUri))
        {
            return null;
        }

        var cached = await TryReadCacheAsync(normalizedUrl, config, cancellationToken);
        if (cached != null)
        {
            if (hash != 0 && cached.WebPage.Hash == hash)
            {
                return new TWebPageNotModified
                {
                    CachedPageViews = cached.Views
                };
            }

            RefreshPhotoFileReferences(cached.WebPage);
            return cached.WebPage;
        }

        var fetchResult = await FetchWithSsrfGuardAsync(initialUri!, config, config.MaxBodyBytes,
            acceptHeader: "text/html,application/xhtml+xml,image/*;q=0.8,*/*;q=0.5", cancellationToken);
        if (fetchResult == null)
        {
            return null;
        }

        Schema.TWebPage? webPage;
        if (IsImageMediaType(fetchResult.MediaType))
        {
            webPage = await BuildDirectImageWebPageAsync(fetchResult, userId, config, cancellationToken);
        }
        else if (IsHtmlOrTextMediaType(fetchResult.MediaType))
        {
            webPage = await ParseHtmlToWebPageAsync(fetchResult, userId, config, cancellationToken);
        }
        else
        {
            return null;
        }

        if (webPage == null)
        {
            return null;
        }

        await TryWriteCacheAsync(normalizedUrl, webPage, config, cancellationToken);

        if (hash != 0 && webPage.Hash == hash)
        {
            return new TWebPageNotModified
            {
                CachedPageViews = webPage.CachedPage is TPage cachedPage ? cachedPage.Views : null
            };
        }

        return webPage;
    }

    private async Task<FetchResult?> FetchWithSsrfGuardAsync(
        Uri initialUri,
        WebPageOptions config,
        int maxBytes,
        string acceptHeader,
        CancellationToken cancellationToken)
    {
        var timeoutSeconds = Math.Clamp(config.TimeoutSeconds, 1, 60);
        var maxRedirects = Math.Clamp(config.MaxRedirects, 0, 10);
        var byteLimit = Math.Max(1024, maxBytes);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var ct = timeoutCts.Token;

        var currentUri = initialUri;
        var client = GetHttpClient(config);

        for (var hop = 0; hop <= maxRedirects; hop++)
        {
            if (!await ValidateHostAndDnsAsync(currentUri, config.AllowPrivateIps, ct))
            {
                _logger.LogWarning("Blocked webpage fetch to {Host} by SSRF policy", currentUri.Host);
                return null;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            if (!string.IsNullOrWhiteSpace(config.UserAgent))
            {
                request.Headers.TryAddWithoutValidation("User-Agent", config.UserAgent);
            }

            request.Headers.TryAddWithoutValidation("Accept", acceptHeader);
            request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");

            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Webpage HTTP fetch failed for {Url}", currentUri);
                return null;
            }

            using (response)
            {
                if (IsRedirect(response.StatusCode))
                {
                    var location = response.Headers.Location;
                    if (location == null || hop == maxRedirects)
                    {
                        return null;
                    }

                    if (!Uri.TryCreate(currentUri, location, out var nextUri) ||
                        !WebPageSsrfGuard.TryValidateUri(nextUri.AbsoluteUri, config.AllowPrivateIps, out var validatedNext))
                    {
                        _logger.LogWarning("Blocked webpage redirect target from {Host}", currentUri.Host);
                        return null;
                    }

                    currentUri = validatedNext!;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                if (response.Content.Headers.ContentLength > byteLimit)
                {
                    _logger.LogDebug("Webpage response for {Url} exceeds max size {MaxBytes}", currentUri, byteLimit);
                    return null;
                }

                var bytes = await ReadBoundedBytesAsync(response.Content, byteLimit, ct);
                if (bytes == null)
                {
                    return null;
                }

                var mediaType = response.Content.Headers.ContentType?.MediaType;
                var charSet = response.Content.Headers.ContentType?.CharSet;
                return new FetchResult(currentUri, bytes, mediaType, charSet);
            }
        }

        return null;
    }

    private async Task<bool> ValidateHostAndDnsAsync(Uri uri, bool allowPrivateIps, CancellationToken cancellationToken)
    {
        if (!WebPageSsrfGuard.TryValidateUri(uri.AbsoluteUri, allowPrivateIps, out _))
        {
            return false;
        }

        if (allowPrivateIps)
        {
            return true;
        }

        var host = uri.DnsSafeHost;
        if (IPAddress.TryParse(host, out var literalIp))
        {
            return !WebPageSsrfGuard.IsBlockedIpAddress(literalIp);
        }

        IPAddress[] addresses;
        try
        {
            addresses = await _dnsResolver(host, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "DNS resolution failed for {Host}", host);
            return false;
        }

        if (addresses.Length == 0)
        {
            return false;
        }

        foreach (var address in addresses)
        {
            if (WebPageSsrfGuard.IsBlockedIpAddress(address))
            {
                return false;
            }
        }

        return true;
    }

    private static async Task<byte[]?> ReadBoundedBytesAsync(HttpContent content, int maxBytes,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        var chunk = new byte[Math.Min(64 * 1024, maxBytes)];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private async Task<Schema.TWebPage?> BuildDirectImageWebPageAsync(
        FetchResult fetch,
        long userId,
        WebPageOptions config,
        CancellationToken cancellationToken)
    {
        if (fetch.Bytes.Length > config.MaxPhotoBytes)
        {
            return null;
        }

        var (photo, hasLargeMedia) = await TryCreateAndStorePhotoAsync(fetch.Bytes, userId, cancellationToken);
        if (photo == null)
        {
            return null;
        }

        var canonicalUrl = fetch.FinalUri.AbsoluteUri;
        var displayUrl = FormatDisplayUrl(canonicalUrl);
        var id = ComputeWebPageId(canonicalUrl);
        var siteName = FormatSiteName(fetch.FinalUri.Host);
        var hash = ComputeWebPageHash(id, canonicalUrl, displayUrl, "photo", siteName, null, null, photo.Id, 0);

        return new Schema.TWebPage
        {
            Id = id,
            Url = canonicalUrl,
            DisplayUrl = displayUrl,
            Hash = hash,
            Type = "photo",
            SiteName = siteName,
            Photo = photo,
            HasLargeMedia = hasLargeMedia
        };
    }

    private async Task<Schema.TWebPage?> ParseHtmlToWebPageAsync(
        FetchResult fetch,
        long userId,
        WebPageOptions config,
        CancellationToken cancellationToken)
    {
        var html = DecodeHtml(fetch.Bytes, fetch.CharSet);
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        var meta = ExtractMetadata(html, fetch.FinalUri);
        var articleBlocks = ExtractArticleBlocks(html, fetch.FinalUri);

        // Fallback title from first H1 block if meta/<title> had none
        if (string.IsNullOrWhiteSpace(meta.Title))
        {
            var firstTitle = articleBlocks.FirstOrDefault(b => b.Kind == ParsedBlockKind.Title);
            if (firstTitle != null)
            {
                meta = meta with { Title = Truncate(firstTitle.PlainText, MaxTitleLength) };
            }
        }

        // Fallback description from first paragraph if meta description was absent
        if (string.IsNullOrWhiteSpace(meta.Description))
        {
            var firstParagraph = articleBlocks.FirstOrDefault(b =>
                b.Kind == ParsedBlockKind.Paragraph && b.PlainText.Length >= 20);
            if (firstParagraph != null)
            {
                meta = meta with { Description = Truncate(firstParagraph.PlainText, MaxDescriptionLength) };
            }
        }

        TPhoto? previewPhoto = null;
        var hasLargeMedia = false;
        if (!string.IsNullOrWhiteSpace(meta.ImageUrl))
        {
            (previewPhoto, hasLargeMedia) = await TryDownloadAndStorePhotoAsync(
                meta.ImageUrl, userId, config, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(meta.Title) &&
            string.IsNullOrWhiteSpace(meta.Description) &&
            previewPhoto == null &&
            articleBlocks.Count == 0)
        {
            return null;
        }

        var canonicalUrl = meta.CanonicalUrl ?? fetch.FinalUri.AbsoluteUri;
        var displayUrl = FormatDisplayUrl(canonicalUrl);
        var siteName = !string.IsNullOrWhiteSpace(meta.SiteName)
            ? Truncate(meta.SiteName, MaxSiteNameLength)
            : FormatSiteName(fetch.FinalUri.Host);
        var pageType = NormalizeWebPageType(meta.OgType);
        var id = ComputeWebPageId(canonicalUrl);

        var cachedPage = BuildInstantViewPage(canonicalUrl, meta.Title, meta.Description, previewPhoto, articleBlocks);
        var blockCount = cachedPage?.Blocks?.Count ?? 0;

        var hash = ComputeWebPageHash(
            id,
            canonicalUrl,
            displayUrl,
            pageType,
            siteName,
            meta.Title,
            meta.Description,
            previewPhoto?.Id ?? 0,
            blockCount);

        var webPage = new Schema.TWebPage
        {
            Id = id,
            Url = canonicalUrl,
            DisplayUrl = displayUrl,
            Hash = hash,
            Type = pageType,
            SiteName = siteName,
            Title = meta.Title,
            Description = meta.Description,
            Author = meta.Author,
            Photo = previewPhoto,
            HasLargeMedia = hasLargeMedia,
            CachedPage = cachedPage
        };

        // Shared flag bit 5 requires BOTH EmbedUrl and EmbedType; bit 6 requires BOTH EmbedWidth and EmbedHeight.
        if (!string.IsNullOrWhiteSpace(meta.EmbedUrl) && !string.IsNullOrWhiteSpace(meta.EmbedType))
        {
            webPage.EmbedUrl = meta.EmbedUrl;
            webPage.EmbedType = meta.EmbedType;
            if (meta.EmbedWidth > 0 && meta.EmbedHeight > 0)
            {
                webPage.EmbedWidth = meta.EmbedWidth;
                webPage.EmbedHeight = meta.EmbedHeight;
            }
        }

        return webPage;
    }

    private async Task<(TPhoto? Photo, bool HasLargeMedia)> TryDownloadAndStorePhotoAsync(
        string imageUrl,
        long userId,
        WebPageOptions config,
        CancellationToken cancellationToken)
    {
        if (!WebPageSsrfGuard.TryValidateUri(imageUrl, config.AllowPrivateIps, out var imageUri))
        {
            return (null, false);
        }

        try
        {
            var imageFetch = await FetchWithSsrfGuardAsync(imageUri!, config, config.MaxPhotoBytes,
                acceptHeader: "image/jpeg,image/png,image/webp,image/gif,*/*;q=0.5", cancellationToken);
            if (imageFetch == null || imageFetch.Bytes.Length == 0)
            {
                return (null, false);
            }

            return await TryCreateAndStorePhotoAsync(imageFetch.Bytes, userId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Preview image download failed for {ImageUrl}", imageUrl);
            return (null, false);
        }
    }

    private async Task<(TPhoto? Photo, bool HasLargeMedia)> TryCreateAndStorePhotoAsync(
        byte[] imageBytes,
        long userId,
        CancellationToken cancellationToken)
    {
        if (_storedFileStorage == null)
        {
            return (null, false);
        }

        var tempDir = Path.Combine(Path.GetTempPath(), $"tg-webpage-{Guid.NewGuid():N}");
        try
        {
            using var sourceImage = Image.Load(imageBytes);
            if (sourceImage.Width <= 0 || sourceImage.Height <= 0)
            {
                return (null, false);
            }

            Directory.CreateDirectory(tempDir);

            var photoId = GeneratePositiveInt64();
            var accessHash = GeneratePositiveInt64();
            var hasLargeMedia = sourceImage.Width >= 400;

            var basePath = Path.Combine(tempDir, "base.jpg");
            sourceImage.Save(basePath, new JpegEncoder { Quality = 85 });
            var baseSize = (int)new FileInfo(basePath).Length;
            await _storedFileStorage.UploadFileAsync(photoId, basePath, cancellationToken);

            var sizes = new TVector<IPhotoSize>();
            var strippedThumb = PaidMediaHelper.TryCreateStrippedThumb(imageBytes);
            if (strippedThumb is { Length: > 3 })
            {
                sizes.Add(new TPhotoStrippedSize
                {
                    Type = "i",
                    Bytes = strippedThumb
                });
            }

            var longestSide = Math.Max(sourceImage.Width, sourceImage.Height);
            foreach (var (type, maxSide, quality) in PhotoSizeSpecs)
            {
                if (type != "m" && longestSide <= PhotoSizeSpecs[0].MaxSide)
                {
                    continue;
                }

                if (type == "y" && longestSide <= PhotoSizeSpecs[1].MaxSide)
                {
                    continue;
                }

                using var resized = sourceImage.Clone(ctx =>
                {
                    if (sourceImage.Width > maxSide || sourceImage.Height > maxSide)
                    {
                        ctx.Resize(new ResizeOptions
                        {
                            Size = new Size(maxSide, maxSide),
                            Mode = ResizeMode.Max
                        });
                    }
                });

                var variantPath = Path.Combine(tempDir, $"thumb_{type}.jpg");
                resized.Save(variantPath, new JpegEncoder { Quality = quality });
                var variantSize = (int)new FileInfo(variantPath).Length;
                await _storedFileStorage.UploadFileAsync(photoId, variantPath, cancellationToken, type);

                sizes.Add(new TPhotoSize
                {
                    Type = type,
                    W = resized.Width,
                    H = resized.Height,
                    Size = variantSize
                });
            }

            var fileReference = _fileReferenceHelper?.Create(AccessHashType.Photo, photoId) ?? [];
            var date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var photo = new TPhoto
            {
                Id = photoId,
                AccessHash = accessHash,
                FileReference = fileReference,
                Date = date,
                DcId = MyTelegramConsts.MediaDcId,
                Sizes = sizes
            };

            if (_commandBus != null)
            {
                try
                {
                    var command = new CreatePhotoCommand(
                        PhotoId.Create(photo.Id),
                        userId,
                        new PhotoItem(
                            photo.Id,
                            photo.AccessHash,
                            photo.FileReference,
                            photo.Date,
                            photo.DcId,
                            baseSize,
                            false,
                            false,
                            IsProfilePhoto: false,
                            Sizes2: [.. photo.Sizes],
                            VideoSizes2: null));
                    await _commandBus.PublishAsync(command, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "CreatePhotoCommand failed for webpage preview photo {PhotoId}", photoId);
                }
            }

            return (photo, hasLargeMedia);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not decode or store webpage preview image");
            return (null, false);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private static TPage? BuildInstantViewPage(
        string canonicalUrl,
        string? title,
        string? description,
        TPhoto? previewPhoto,
        List<ParsedArticleBlock> parsedBlocks)
    {
        var hasContentBlock = parsedBlocks.Any(b => b.Kind is ParsedBlockKind.Paragraph
            or ParsedBlockKind.Header
            or ParsedBlockKind.Subheader
            or ParsedBlockKind.Blockquote
            or ParsedBlockKind.Preformatted
            or ParsedBlockKind.List);

        if (!hasContentBlock)
        {
            return null;
        }

        var blocks = new TVector<IPageBlock>();
        var photos = new TVector<IPhoto>();

        var hasTitleBlock = parsedBlocks.Any(b => b.Kind == ParsedBlockKind.Title);
        if (!hasTitleBlock && !string.IsNullOrWhiteSpace(title))
        {
            blocks.Add(new TPageBlockTitle
            {
                Text = new TTextPlain { Text = title }
            });
        }

        if (!string.IsNullOrWhiteSpace(description) &&
            !string.Equals(description, title, StringComparison.OrdinalIgnoreCase))
        {
            var hasSubtitle = parsedBlocks.Any(b => b.Kind == ParsedBlockKind.Subtitle);
            if (!hasSubtitle)
            {
                blocks.Add(new TPageBlockSubtitle
                {
                    Text = new TTextPlain { Text = description }
                });
            }
        }

        if (previewPhoto != null)
        {
            photos.Add(previewPhoto);
            blocks.Add(new TPageBlockPhoto
            {
                PhotoId = previewPhoto.Id,
                Caption = new TPageCaption
                {
                    Text = new TTextEmpty(),
                    Credit = new TTextEmpty()
                }
            });
        }

        foreach (var block in parsedBlocks)
        {
            if (blocks.Count >= MaxPageBlocks)
            {
                break;
            }

            switch (block.Kind)
            {
                case ParsedBlockKind.Title:
                    blocks.Add(new TPageBlockTitle { Text = block.RichText });
                    break;
                case ParsedBlockKind.Subtitle:
                    blocks.Add(new TPageBlockSubtitle { Text = block.RichText });
                    break;
                case ParsedBlockKind.Header:
                    blocks.Add(new TPageBlockHeader { Text = block.RichText });
                    break;
                case ParsedBlockKind.Subheader:
                    blocks.Add(new TPageBlockSubheader { Text = block.RichText });
                    break;
                case ParsedBlockKind.Paragraph:
                    blocks.Add(new TPageBlockParagraph { Text = block.RichText });
                    break;
                case ParsedBlockKind.Blockquote:
                    blocks.Add(new TPageBlockBlockquote
                    {
                        Text = block.RichText,
                        Caption = new TTextEmpty()
                    });
                    break;
                case ParsedBlockKind.Preformatted:
                    blocks.Add(new TPageBlockPreformatted
                    {
                        Text = new TTextPlain { Text = block.PlainText },
                        Language = block.Language ?? string.Empty
                    });
                    break;
                case ParsedBlockKind.List when block.ListItems is { Count: > 0 }:
                    blocks.Add(new TPageBlockList
                    {
                        Items = new TVector<IPageListItem>(block.ListItems
                            .Take(MaxListItems)
                            .Select(item => (IPageListItem)new TPageListItemText { Text = item })
                            .ToList())
                    });
                    break;
                case ParsedBlockKind.Divider:
                    blocks.Add(new TPageBlockDivider());
                    break;
            }
        }

        if (blocks.Count == 0)
        {
            return null;
        }

        return new TPage
        {
            V2 = true,
            Part = false,
            Rtl = IsMostlyRtl(title, description),
            Url = canonicalUrl,
            Blocks = blocks,
            Photos = photos,
            Documents = [],
            Views = 1
        };
    }

    private async Task<CachedWebPage?> TryReadCacheAsync(string normalizedUrl, WebPageOptions config,
        CancellationToken cancellationToken)
    {
        if (_mongoDatabase == null || config.CacheSeconds <= 0)
        {
            return null;
        }

        try
        {
            var doc = await _mongoDatabase.GetCollection<BsonDocument>(CollectionName)
                .Find(Builders<BsonDocument>.Filter.Eq("_id", ComputeCacheKey(normalizedUrl)))
                .FirstOrDefaultAsync(cancellationToken);

            if (doc == null)
            {
                return null;
            }

            if (doc.TryGetValue("CachedAt", out var cachedAtVal) && cachedAtVal.IsValidDateTime)
            {
                var age = DateTime.UtcNow - cachedAtVal.ToUniversalTime();
                if (age > TimeSpan.FromSeconds(config.CacheSeconds))
                {
                    return null;
                }
            }

            if (!doc.TryGetValue("Payload", out var payloadVal) || !payloadVal.IsBsonBinaryData)
            {
                return null;
            }

            var bytes = payloadVal.AsBsonBinaryData.Bytes;
            if (bytes.Length == 0)
            {
                return null;
            }

            var memory = new ReadOnlyMemory<byte>(bytes);
            if (memory.Read<MyTelegram.Schema.IWebPage>() is not Schema.TWebPage webPage)
            {
                return null;
            }

            int? views = null;
            if (doc.TryGetValue("Views", out var viewsVal) && viewsVal.IsNumeric)
            {
                var v = viewsVal.ToInt32();
                if (v > 0)
                {
                    views = v;
                }
            }

            return new CachedWebPage(webPage, views);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "WebPage cache lookup failed for {Url}", normalizedUrl);
            return null;
        }
    }

    private async Task TryWriteCacheAsync(string normalizedUrl, Schema.TWebPage webPage, WebPageOptions config,
        CancellationToken cancellationToken)
    {
        if (_mongoDatabase == null || config.CacheSeconds <= 0)
        {
            return;
        }

        try
        {
            var collection = _mongoDatabase.GetCollection<BsonDocument>(CollectionName);
            await EnsureTtlIndexAsync(collection, config.CacheSeconds, cancellationToken);

            var payloadBytes = webPage.ToBytes();
            var views = webPage.CachedPage is TPage p ? p.Views ?? 1 : 0;

            var document = new BsonDocument
            {
                ["_id"] = ComputeCacheKey(normalizedUrl),
                ["Url"] = normalizedUrl,
                ["CanonicalUrl"] = webPage.Url,
                ["WebPageId"] = webPage.Id,
                ["Hash"] = webPage.Hash,
                ["Views"] = views,
                ["Payload"] = new BsonBinaryData(payloadBytes),
                ["CachedAt"] = DateTime.UtcNow
            };

            await collection.ReplaceOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", document["_id"]),
                document,
                new ReplaceOptions { IsUpsert = true },
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "WebPage cache write failed for {Url}", normalizedUrl);
        }
    }

    private async Task EnsureTtlIndexAsync(IMongoCollection<BsonDocument> collection, int cacheSeconds,
        CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _indexInitialized, 1) == 1)
        {
            return;
        }

        try
        {
            await collection.Indexes.CreateOneAsync(
                new CreateIndexModel<BsonDocument>(
                    Builders<BsonDocument>.IndexKeys.Ascending("CachedAt"),
                    new CreateIndexOptions
                    {
                        Name = "web_pages_ttl",
                        ExpireAfter = TimeSpan.FromSeconds(Math.Max(60, cacheSeconds))
                    }),
                cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not create TTL index on {Collection}", CollectionName);
        }
    }

    private void RefreshPhotoFileReferences(Schema.TWebPage webPage)
    {
        if (_fileReferenceHelper == null)
        {
            return;
        }

        if (webPage.Photo is TPhoto mainPhoto)
        {
            mainPhoto.FileReference = _fileReferenceHelper.Create(AccessHashType.Photo, mainPhoto.Id);
        }

        if (webPage.CachedPage is TPage page && page.Photos != null)
        {
            foreach (var p in page.Photos.OfType<TPhoto>())
            {
                p.FileReference = _fileReferenceHelper.Create(AccessHashType.Photo, p.Id);
            }
        }
    }

    private HttpClient GetHttpClient(WebPageOptions config)
    {
        if (_injectedHttpClient != null)
        {
            return _injectedHttpClient;
        }

        return config.AllowPrivateIps ? SharedPrivateAllowedHttpClient : SharedPublicHttpClient;
    }

    private static HttpClient CreatePinnedHttpClient(bool allowPrivateIps)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, cancellationToken) =>
            {
                var host = context.DnsEndPoint.Host;
                IPAddress[] addresses;
                if (IPAddress.TryParse(host, out var literalIp))
                {
                    addresses = [literalIp];
                }
                else
                {
                    addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
                }

                if (addresses.Length == 0)
                {
                    throw new HttpRequestException($"DNS returned no addresses for {host}.");
                }

                if (!allowPrivateIps)
                {
                    foreach (var ip in addresses)
                    {
                        if (WebPageSsrfGuard.IsBlockedIpAddress(ip))
                        {
                            throw new HttpRequestException($"Blocked SSRF connection to non-public address for {host}.");
                        }
                    }
                }

                Exception? lastError = null;
                foreach (var ip in addresses)
                {
                    var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true
                    };
                    try
                    {
                        await socket.ConnectAsync(ip, context.DnsEndPoint.Port, cancellationToken);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex)
                    {
                        socket.Dispose();
                        lastError = ex;
                    }
                }

                throw lastError ?? new HttpRequestException($"Failed to connect to {host}.");
            }
        };

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private static bool IsRedirect(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool IsImageMediaType(string? mediaType) =>
        !string.IsNullOrWhiteSpace(mediaType) &&
        mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
        !mediaType.Equals("image/svg+xml", StringComparison.OrdinalIgnoreCase);

    private static bool IsHtmlOrTextMediaType(string? mediaType) =>
        string.IsNullOrWhiteSpace(mediaType)
        || mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase)
        || mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase)
        || mediaType.Equals("text/plain", StringComparison.OrdinalIgnoreCase);

    internal static string DecodeHtml(byte[] bytes, string? headerCharSet)
    {
        Encoding? encoding = TryGetEncoding(headerCharSet);

        if (encoding == null)
        {
            // Peek ASCII prefix for <meta charset="..."> or content="...charset=..."
            var headSample = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
            var charsetMatch = MetaCharsetRegex().Match(headSample);
            if (charsetMatch.Success)
            {
                encoding = TryGetEncoding(charsetMatch.Groups[1].Value);
            }
        }

        return (encoding ?? Encoding.UTF8).GetString(bytes);
    }

    private static Encoding? TryGetEncoding(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        try
        {
            return Encoding.GetEncoding(name.Trim().Trim('"', '\''));
        }
        catch
        {
            return null;
        }
    }

    internal static ParsedWebPageMetadata ExtractMetadata(string html, Uri baseUri)
    {
        var metaMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in MetaTagRegex().Matches(html))
        {
            var attrs = ParseHtmlAttributes(match.Groups[1].Value);
            var key = attrs.TryGetValue("property", out var prop) && !string.IsNullOrWhiteSpace(prop)
                ? prop.Trim()
                : attrs.TryGetValue("name", out var name) && !string.IsNullOrWhiteSpace(name)
                    ? name.Trim()
                    : null;

            if (key == null || !attrs.TryGetValue("content", out var content) || string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            var decoded = CleanText(WebUtility.HtmlDecode(content));
            if (!string.IsNullOrWhiteSpace(decoded) && !metaMap.ContainsKey(key))
            {
                metaMap[key] = decoded;
            }
        }

        string? htmlTitle = null;
        var titleMatch = TitleTagRegex().Match(html);
        if (titleMatch.Success)
        {
            htmlTitle = CleanText(WebUtility.HtmlDecode(StripTags(titleMatch.Groups[1].Value)));
        }

        string? canonicalHref = null;
        foreach (Match linkMatch in LinkTagRegex().Matches(html))
        {
            var attrs = ParseHtmlAttributes(linkMatch.Groups[1].Value);
            if (attrs.TryGetValue("rel", out var rel) &&
                rel.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Any(token => token.Equals("canonical", StringComparison.OrdinalIgnoreCase)) &&
                attrs.TryGetValue("href", out var href) &&
                !string.IsNullOrWhiteSpace(href))
            {
                canonicalHref = ResolveHttpUrl(baseUri, WebUtility.HtmlDecode(href.Trim()));
                if (canonicalHref != null)
                {
                    break;
                }
            }
        }

        var title = FirstNonEmpty(
            GetMeta(metaMap, "og:title"),
            GetMeta(metaMap, "twitter:title"),
            htmlTitle);

        var description = FirstNonEmpty(
            GetMeta(metaMap, "og:description"),
            GetMeta(metaMap, "twitter:description"),
            GetMeta(metaMap, "description"));

        var siteName = FirstNonEmpty(
            GetMeta(metaMap, "og:site_name"),
            GetMeta(metaMap, "application-name"));

        var author = FirstNonEmpty(
            GetMeta(metaMap, "author"),
            GetMeta(metaMap, "article:author"));

        var ogType = GetMeta(metaMap, "og:type");

        var canonicalUrl = FirstNonEmpty(
            ResolveHttpUrl(baseUri, GetMeta(metaMap, "og:url")),
            canonicalHref);

        var imageUrl = FirstNonEmpty(
            ResolveHttpUrl(baseUri, GetMeta(metaMap, "og:image:secure_url")),
            ResolveHttpUrl(baseUri, GetMeta(metaMap, "og:image")),
            ResolveHttpUrl(baseUri, GetMeta(metaMap, "twitter:image")),
            ResolveHttpUrl(baseUri, GetMeta(metaMap, "twitter:image:src")));

        var embedUrl = ResolveHttpUrl(baseUri, FirstNonEmpty(
            GetMeta(metaMap, "og:video:secure_url"),
            GetMeta(metaMap, "og:video:url"),
            GetMeta(metaMap, "og:video")));
        var embedType = GetMeta(metaMap, "og:video:type");
        int.TryParse(GetMeta(metaMap, "og:video:width"), out var embedWidth);
        int.TryParse(GetMeta(metaMap, "og:video:height"), out var embedHeight);

        return new ParsedWebPageMetadata(
            Title: Truncate(title, MaxTitleLength),
            Description: Truncate(description, MaxDescriptionLength),
            SiteName: Truncate(siteName, MaxSiteNameLength),
            Author: Truncate(author, MaxAuthorLength),
            OgType: ogType,
            CanonicalUrl: canonicalUrl,
            ImageUrl: imageUrl,
            EmbedUrl: embedUrl,
            EmbedType: embedType,
            EmbedWidth: embedWidth > 0 ? embedWidth : null,
            EmbedHeight: embedHeight > 0 ? embedHeight : null);
    }

    internal static List<ParsedArticleBlock> ExtractArticleBlocks(string html, Uri baseUri)
    {
        var cleaned = HtmlCommentRegex().Replace(html, string.Empty);
        cleaned = NonContentBlockRegex().Replace(cleaned, string.Empty);

        var container = ExtractFirstContainer(cleaned, "article")
                        ?? ExtractFirstContainer(cleaned, "main");
        if (container == null)
        {
            container = ExtractFirstContainer(cleaned, "body") ?? cleaned;
            container = BodyChromeRegex().Replace(container, string.Empty);
        }

        var blocks = new List<ParsedArticleBlock>();
        var titleEmitted = false;

        foreach (Match match in ArticleElementRegex().Matches(container))
        {
            if (blocks.Count >= MaxPageBlocks)
            {
                break;
            }

            if (match.Groups["hr"].Success)
            {
                blocks.Add(new ParsedArticleBlock(ParsedBlockKind.Divider, new TTextEmpty(), string.Empty));
                continue;
            }

            var tag = match.Groups["tag"].Value.ToLowerInvariant();
            var attrsText = match.Groups["attrs"].Value;
            var inner = match.Groups["inner"].Value;

            switch (tag)
            {
                case "h1":
                {
                    var rich = ParseRichText(inner, baseUri, out var plain);
                    if (string.IsNullOrWhiteSpace(plain)) break;
                    if (!titleEmitted)
                    {
                        titleEmitted = true;
                        blocks.Add(new ParsedArticleBlock(ParsedBlockKind.Title, rich, plain));
                    }
                    else
                    {
                        blocks.Add(new ParsedArticleBlock(ParsedBlockKind.Header, rich, plain));
                    }
                    break;
                }
                case "h2":
                {
                    var rich = ParseRichText(inner, baseUri, out var plain);
                    if (string.IsNullOrWhiteSpace(plain)) break;
                    var kind = blocks.Count == 1 && blocks[0].Kind == ParsedBlockKind.Title && plain.Length <= 200
                        ? ParsedBlockKind.Subtitle
                        : ParsedBlockKind.Header;
                    blocks.Add(new ParsedArticleBlock(kind, rich, plain));
                    break;
                }
                case "h3" or "h4" or "h5" or "h6":
                {
                    var rich = ParseRichText(inner, baseUri, out var plain);
                    if (string.IsNullOrWhiteSpace(plain)) break;
                    blocks.Add(new ParsedArticleBlock(ParsedBlockKind.Subheader, rich, plain));
                    break;
                }
                case "p":
                {
                    var rich = ParseRichText(inner, baseUri, out var plain);
                    if (string.IsNullOrWhiteSpace(plain)) break;
                    blocks.Add(new ParsedArticleBlock(ParsedBlockKind.Paragraph, rich, plain));
                    break;
                }
                case "blockquote":
                {
                    var rich = ParseRichText(inner, baseUri, out var plain);
                    if (string.IsNullOrWhiteSpace(plain)) break;
                    blocks.Add(new ParsedArticleBlock(ParsedBlockKind.Blockquote, rich, plain));
                    break;
                }
                case "pre":
                {
                    var language = ExtractCodeLanguage(attrsText, inner);
                    var decodedCode = WebUtility.HtmlDecode(HtmlTagRegex().Replace(inner, string.Empty)).Trim('\r', '\n');
                    if (string.IsNullOrWhiteSpace(decodedCode)) break;
                    blocks.Add(new ParsedArticleBlock(
                        ParsedBlockKind.Preformatted,
                        new TTextPlain { Text = decodedCode },
                        decodedCode,
                        Language: language));
                    break;
                }
                case "ul" or "ol":
                {
                    var items = new List<IRichText>();
                    foreach (Match liMatch in ListItemRegex().Matches(inner))
                    {
                        if (items.Count >= MaxListItems) break;
                        var itemRich = ParseRichText(liMatch.Groups[1].Value, baseUri, out var itemPlain);
                        if (!string.IsNullOrWhiteSpace(itemPlain))
                        {
                            items.Add(itemRich);
                        }
                    }

                    if (items.Count > 0)
                    {
                        blocks.Add(new ParsedArticleBlock(
                            ParsedBlockKind.List,
                            new TTextEmpty(),
                            string.Empty,
                            ListItems: items));
                    }
                    break;
                }
            }
        }

        return blocks;
    }

    internal static IRichText ParseRichText(string htmlFragment, Uri baseUri, out string plainText)
    {
        var nodes = new List<IRichText>();
        var plainBuilder = new StringBuilder();
        var cursor = 0;

        foreach (Match match in InlineFormatRegex().Matches(htmlFragment))
        {
            if (match.Index > cursor)
            {
                AppendPlain(htmlFragment[cursor..match.Index], nodes, plainBuilder);
            }

            var tag = match.Groups["tag"].Value.ToLowerInvariant();
            var attrsText = match.Groups["attrs"].Value;
            var inner = match.Groups["inner"].Value;
            var innerText = CleanText(WebUtility.HtmlDecode(StripTags(inner)));

            if (!string.IsNullOrWhiteSpace(innerText))
            {
                var innerPlain = new TTextPlain { Text = innerText };
                IRichText formatted = tag switch
                {
                    "b" or "strong" => new TTextBold { Text = innerPlain },
                    "i" or "em" => new TTextItalic { Text = innerPlain },
                    "u" => new TTextUnderline { Text = innerPlain },
                    "s" or "del" or "strike" => new TTextStrike { Text = innerPlain },
                    "code" => new TTextFixed { Text = innerPlain },
                    "a" => BuildLinkRichText(innerPlain, attrsText, baseUri),
                    _ => innerPlain
                };

                nodes.Add(formatted);
                plainBuilder.Append(innerText);
            }

            cursor = match.Index + match.Length;
        }

        if (cursor < htmlFragment.Length)
        {
            AppendPlain(htmlFragment[cursor..], nodes, plainBuilder);
        }

        plainText = CleanText(plainBuilder.ToString());
        if (nodes.Count == 0 || string.IsNullOrWhiteSpace(plainText))
        {
            plainText = string.Empty;
            return new TTextEmpty();
        }

        return nodes.Count == 1
            ? nodes[0]
            : new TTextConcat { Texts = new TVector<IRichText>(nodes) };
    }

    private static void AppendPlain(string rawSlice, List<IRichText> nodes, StringBuilder plainBuilder)
    {
        var decoded = WebUtility.HtmlDecode(StripTags(rawSlice));
        var collapsed = WhitespaceRegex().Replace(decoded, " ");
        if (nodes.Count == 0)
        {
            collapsed = collapsed.TrimStart();
        }

        if (collapsed.Length > 0)
        {
            nodes.Add(new TTextPlain { Text = collapsed });
            plainBuilder.Append(collapsed);
        }
    }

    private static IRichText BuildLinkRichText(TTextPlain innerPlain, string attrsText, Uri baseUri)
    {
        var attrs = ParseHtmlAttributes(attrsText);
        if (attrs.TryGetValue("href", out var href) && !string.IsNullOrWhiteSpace(href))
        {
            var resolved = ResolveHttpUrl(baseUri, WebUtility.HtmlDecode(href.Trim()));
            if (resolved != null)
            {
                return new TTextUrl
                {
                    Text = innerPlain,
                    Url = resolved,
                    WebpageId = 0
                };
            }
        }

        return innerPlain;
    }

    private static string? ExtractCodeLanguage(string preAttrs, string inner)
    {
        var lang = ExtractLanguageFromAttrText(preAttrs);
        if (!string.IsNullOrEmpty(lang))
        {
            return lang;
        }

        var codeTagMatch = CodeOpeningTagRegex().Match(inner);
        return codeTagMatch.Success ? ExtractLanguageFromAttrText(codeTagMatch.Groups[1].Value) : null;
    }

    private static string? ExtractLanguageFromAttrText(string attrsText)
    {
        var attrs = ParseHtmlAttributes(attrsText);
        if (attrs.TryGetValue("class", out var cls))
        {
            foreach (var token in cls.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (token.StartsWith("language-", StringComparison.OrdinalIgnoreCase) && token.Length > 9)
                {
                    return token[9..];
                }

                if (token.StartsWith("lang-", StringComparison.OrdinalIgnoreCase) && token.Length > 5)
                {
                    return token[5..];
                }
            }
        }

        return attrs.TryGetValue("data-lang", out var dataLang) && !string.IsNullOrWhiteSpace(dataLang)
            ? dataLang.Trim()
            : null;
    }

    private static string? ExtractFirstContainer(string html, string tagName)
    {
        var match = tagName switch
        {
            "article" => ArticleContainerRegex().Match(html),
            "main" => MainContainerRegex().Match(html),
            "body" => BodyContainerRegex().Match(html),
            _ => Match.Empty
        };
        return match.Success ? match.Groups[1].Value : null;
    }

    private static Dictionary<string, string> ParseHtmlAttributes(string attrsText)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(attrsText))
        {
            return dict;
        }

        foreach (Match m in HtmlAttributeRegex().Matches(attrsText))
        {
            var name = m.Groups["name"].Value;
            var val = m.Groups["dq"].Success
                ? m.Groups["dq"].Value
                : m.Groups["sq"].Success
                    ? m.Groups["sq"].Value
                    : m.Groups["uq"].Value;
            dict[name] = val;
        }

        return dict;
    }

    private static string? ResolveHttpUrl(Uri baseUri, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        if (!Uri.TryCreate(baseUri, candidate.Trim(), out var resolved))
        {
            return null;
        }

        return resolved.Scheme == Uri.UriSchemeHttp || resolved.Scheme == Uri.UriSchemeHttps
            ? resolved.AbsoluteUri
            : null;
    }

    internal static string FormatDisplayUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url;
        }

        var display = $"{uri.Authority}{uri.PathAndQuery}";
        if (uri.PathAndQuery == "/")
        {
            display = uri.Authority;
        }
        else if (display.EndsWith('/'))
        {
            display = display.TrimEnd('/');
        }

        return display;
    }

    private static string FormatSiteName(string host)
    {
        var h = host.Trim();
        if (h.StartsWith("www.", StringComparison.OrdinalIgnoreCase) && h.Length > 4)
        {
            h = h[4..];
        }

        return Truncate(h, MaxSiteNameLength) ?? h;
    }

    private static string NormalizeWebPageType(string? ogType)
    {
        if (string.IsNullOrWhiteSpace(ogType))
        {
            return "article";
        }

        var t = ogType.Trim().ToLowerInvariant();
        if (t.StartsWith("video", StringComparison.Ordinal)) return "video";
        if (t is "photo" or "image") return "photo";
        if (t == "profile") return "profile";
        if (t == "app") return "app";
        if (t == "document") return "document";
        if (t == "gif") return "gif";
        return "article";
    }

    internal static long ComputeWebPageId(string canonicalUrl)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalUrl));
        var id = BitConverter.ToInt64(digest, 0) & long.MaxValue;
        return id == 0 ? 1L : id;
    }

    internal static int ComputeWebPageHash(
        long id,
        string url,
        string displayUrl,
        string? type,
        string? siteName,
        string? title,
        string? description,
        long photoId,
        int blockCount)
    {
        var fingerprint = $"{url}\n{displayUrl}\n{type}\n{siteName}\n{title}\n{description}\n{photoId}\n{blockCount}";
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint));
        var parts = new long[6];
        parts[0] = id;
        parts[1] = photoId;
        for (var i = 0; i < 4; i++)
        {
            parts[2 + i] = BitConverter.ToInt64(digest, i * 8);
        }

        var h64 = (ulong)VectorHashHelper.ComputeNonZeroHash(parts);
        var folded = (int)((h64 ^ (h64 >> 32)) & 0x7FFFFFFFUL);
        return folded == 0 ? 1 : folded;
    }

    private static string ComputeCacheKey(string normalizedUrl) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedUrl)));

    private static long GeneratePositiveInt64()
    {
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        var value = BitConverter.ToInt64(bytes) & long.MaxValue;
        return value == 0 ? 1L : value;
    }

    private static bool IsMostlyRtl(string? title, string? description)
    {
        var sample = $"{title} {description}";
        var rtl = 0;
        var ltr = 0;
        foreach (var ch in sample)
        {
            if (ch is >= '\u0590' and <= '\u08FF' or >= '\uFB1D' and <= '\uFEFC')
            {
                rtl++;
            }
            else if (char.IsLetter(ch))
            {
                ltr++;
            }
        }

        return rtl > ltr;
    }

    private static string? GetMeta(Dictionary<string, string> map, string key) =>
        map.TryGetValue(key, out var val) ? val : null;

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
            {
                return v.Trim();
            }
        }

        return null;
    }

    private static string? Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var cleaned = CleanText(text);
        if (cleaned.Length <= maxLength)
        {
            return cleaned;
        }

        return cleaned[..maxLength];
    }

    private static string StripTags(string html) => HtmlTagRegex().Replace(html, " ");

    private static string CleanText(string text) => WhitespaceRegex().Replace(text, " ").Trim();

    [GeneratedRegex(@"<meta\b([^>]*)/?>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex MetaTagRegex();

    [GeneratedRegex(@"<link\b([^>]*)/?>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex LinkTagRegex();

    [GeneratedRegex(@"<title\b[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex TitleTagRegex();

    [GeneratedRegex(@"charset\s*=\s*[""']?([a-zA-Z0-9_\-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MetaCharsetRegex();

    [GeneratedRegex(@"(?<name>[a-zA-Z0-9_:\-]+)\s*=\s*(?:""(?<dq>[^""]*)""|'(?<sq>[^']*)'|(?<uq>[^\s""'=<>`]+))",
        RegexOptions.CultureInvariant)]
    private static partial Regex HtmlAttributeRegex();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlCommentRegex();

    [GeneratedRegex(@"<(script|style|noscript|svg|template)\b[^>]*>.*?</\1>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex NonContentBlockRegex();

    [GeneratedRegex(@"<(nav|header|footer|aside|form)\b[^>]*>.*?</\1>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex BodyChromeRegex();

    [GeneratedRegex(@"(?<hr><hr\b[^>]*/?>)|<(?<tag>h[1-6]|p|blockquote|pre|ul|ol)\b(?<attrs>[^>]*)>(?<inner>.*?)</\k<tag>>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex ArticleElementRegex();

    [GeneratedRegex(@"<li\b[^>]*>(.*?)</li>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex ListItemRegex();

    [GeneratedRegex(@"<(?<tag>strong|b|em|i|u|s|del|strike|code|a)\b(?<attrs>[^>]*)>(?<inner>.*?)</\k<tag>>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex InlineFormatRegex();

    [GeneratedRegex(@"<code\b([^>]*)>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex CodeOpeningTagRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"<article\b[^>]*>(.*?)</article>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex ArticleContainerRegex();

    [GeneratedRegex(@"<main\b[^>]*>(.*?)</main>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex MainContainerRegex();

    [GeneratedRegex(@"<body\b[^>]*>(.*?)</body>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex BodyContainerRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    private sealed record FetchResult(Uri FinalUri, byte[] Bytes, string? MediaType, string? CharSet);

    private sealed record CachedWebPage(Schema.TWebPage WebPage, int? Views);

    internal sealed record ParsedWebPageMetadata(
        string? Title,
        string? Description,
        string? SiteName,
        string? Author,
        string? OgType,
        string? CanonicalUrl,
        string? ImageUrl,
        string? EmbedUrl,
        string? EmbedType,
        int? EmbedWidth,
        int? EmbedHeight);

    internal enum ParsedBlockKind
    {
        Title,
        Subtitle,
        Header,
        Subheader,
        Paragraph,
        Blockquote,
        Preformatted,
        List,
        Divider
    }

    internal sealed record ParsedArticleBlock(
        ParsedBlockKind Kind,
        IRichText RichText,
        string PlainText,
        string? Language = null,
        List<IRichText>? ListItems = null);
}
