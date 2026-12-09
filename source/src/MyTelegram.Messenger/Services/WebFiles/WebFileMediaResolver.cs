using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Documents;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Services.WebFiles;

/// <summary>
/// Resolves <c>inputWebFileGeoPointLocation</c> (static map tile) and
/// <c>inputWebFileAudioAlbumThumbLocation</c> (music cover lookup) with strict SSRF protection
/// and MongoDB caching in <c>web_file_cache</c>.
/// </summary>
public interface IWebFileMediaResolver
{
    Task<WebFileBody?> ResolveGeoPointAsync(TInputWebFileGeoPointLocation location, CancellationToken cancellationToken = default);

    Task<WebFileBody?> ResolveAudioAlbumThumbAsync(TInputWebFileAudioAlbumThumbLocation location, CancellationToken cancellationToken = default);
}

public sealed class WebFileMediaResolver : IWebFileMediaResolver, ISingletonDependency
{
    private readonly IMongoDatabase _mongoDatabase;
    private readonly IOptionsMonitor<MyTelegramMessengerServerOptions> _options;
    private readonly IDocumentReader? _documentReader;
    private readonly ILogger<WebFileMediaResolver> _logger;
    private readonly HttpClient _httpClient;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _dnsResolver;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public WebFileMediaResolver(
        IMongoDatabase mongoDatabase,
        IOptionsMonitor<MyTelegramMessengerServerOptions> options,
        ILogger<WebFileMediaResolver> logger,
        IDocumentReader? documentReader = null)
        : this(mongoDatabase, options, logger, documentReader, httpClient: null, dnsResolver: null)
    {
    }

    internal WebFileMediaResolver(
        IMongoDatabase mongoDatabase,
        IOptionsMonitor<MyTelegramMessengerServerOptions> options,
        ILogger<WebFileMediaResolver> logger,
        IDocumentReader? documentReader = null,
        HttpClient? httpClient = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null)
    {
        _mongoDatabase = mongoDatabase;
        _options = options;
        _documentReader = documentReader;
        _logger = logger;
        _httpClient = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        _dnsResolver = dnsResolver ?? ((host, ct) => Dns.GetHostAddressesAsync(host, ct));
    }

    public async Task<WebFileBody?> ResolveGeoPointAsync(
        TInputWebFileGeoPointLocation location,
        CancellationToken cancellationToken = default)
    {
        var config = _options.CurrentValue.WebFiles;
        if (!config.GeoTileEnabled || string.IsNullOrWhiteSpace(config.GeoTileUrlTemplate))
        {
            return null;
        }

        if (location.GeoPoint is not TInputGeoPoint geo)
        {
            RpcErrors.RpcErrors400.LocationInvalid.ThrowRpcError();
            return null;
        }

        if (double.IsNaN(geo.Lat) || double.IsInfinity(geo.Lat) || geo.Lat < -85.0511 || geo.Lat > 85.0511 ||
            double.IsNaN(geo.Long) || double.IsInfinity(geo.Long) || geo.Long < -180.0 || geo.Long > 180.0 ||
            location.W is < 16 or > 1024 ||
            location.H is < 16 or > 1024 ||
            location.Zoom is < 1 or > 20 ||
            location.Scale is < 1 or > 3)
        {
            RpcErrors.RpcErrors400.LocationInvalid.ThrowRpcError();
            return null;
        }

        var (tileX, tileY) = LatLonToTile(geo.Lat, geo.Long, location.Zoom);
        var url = config.GeoTileUrlTemplate
            .Replace("{z}", location.Zoom.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{x}", tileX.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{y}", tileY.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{lat}", geo.Lat.ToString("F6", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{lon}", geo.Long.ToString("F6", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{w}", location.W.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{h}", location.H.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{scale}", location.Scale.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);

        var cacheKey = $"geo:{location.Zoom}:{tileX}:{tileY}:{location.W}x{location.H}@{location.Scale}:{url}";
        return await FetchCachedSafeAsync(cacheKey, url, "image/png", cancellationToken);
    }

    public async Task<WebFileBody?> ResolveAudioAlbumThumbAsync(
        TInputWebFileAudioAlbumThumbLocation location,
        CancellationToken cancellationToken = default)
    {
        var config = _options.CurrentValue.WebFiles;
        if (!config.AudioCoverLookupEnabled || string.IsNullOrWhiteSpace(config.AudioCoverSearchUrl))
        {
            return null;
        }

        var title = location.Title?.Trim();
        var performer = location.Performer?.Trim();

        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(performer) &&
            location.Document is TInputDocument inputDoc && inputDoc.Id > 0 && _documentReader != null)
        {
            var doc = await _documentReader.GetAsync(inputDoc.Id, cancellationToken);
            if (doc != null)
            {
                var mapped = _documentReader.Map(doc);
                var audioAttr = mapped.Attributes?.OfType<TDocumentAttributeAudio>().FirstOrDefault();
                if (audioAttr != null)
                {
                    title = audioAttr.Title?.Trim();
                    performer = audioAttr.Performer?.Trim();
                }
            }
        }

        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(performer))
        {
            RpcErrors.RpcErrors400.LocationInvalid.ThrowRpcError();
            return null;
        }

        var query = string.Join(" ", new[] { performer, title }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var cacheKey = $"album:{(location.Small ? "s" : "l")}:{query.ToLowerInvariant()}";
        var cached = await ReadCacheAsync(cacheKey, cancellationToken);
        if (cached != null)
        {
            return cached;
        }

        var separator = config.AudioCoverSearchUrl.Contains('?') ? "&" : "?";
        var searchUrl = $"{config.AudioCoverSearchUrl}{separator}term={Uri.EscapeDataString(query)}&media=music&entity=song&limit=1";
        var jsonBody = await DownloadSafeAsync(searchUrl, "application/json", cancellationToken);
        if (jsonBody == null || jsonBody.Bytes.Length == 0)
        {
            return null;
        }

        string? artworkUrl = null;
        try
        {
            using var doc = JsonDocument.Parse(jsonBody.Bytes);
            if (doc.RootElement.TryGetProperty("results", out var results) &&
                results.ValueKind == JsonValueKind.Array &&
                results.GetArrayLength() > 0)
            {
                var first = results[0];
                if (first.TryGetProperty("artworkUrl100", out var art100) && art100.ValueKind == JsonValueKind.String)
                {
                    artworkUrl = art100.GetString();
                }
                else if (first.TryGetProperty("artworkUrl60", out var art60) && art60.ValueKind == JsonValueKind.String)
                {
                    artworkUrl = art60.GetString();
                }
            }
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "Could not parse audio album cover search response");
            return null;
        }

        if (string.IsNullOrWhiteSpace(artworkUrl))
        {
            return null;
        }

        if (!location.Small)
        {
            artworkUrl = artworkUrl.Replace("100x100bb", "600x600bb", StringComparison.OrdinalIgnoreCase)
                                   .Replace("100x100", "600x600", StringComparison.OrdinalIgnoreCase);
        }

        return await FetchCachedSafeAsync(cacheKey, artworkUrl, "image/jpeg", cancellationToken);
    }

    internal static (int X, int Y) LatLonToTile(double latDeg, double lonDeg, int zoom)
    {
        var n = 1 << Math.Clamp(zoom, 0, 20);
        var x = (int)Math.Floor((lonDeg + 180.0) / 360.0 * n);
        var latRad = latDeg * Math.PI / 180.0;
        var y = (int)Math.Floor((1.0 - Math.Log(Math.Tan(latRad) + 1.0 / Math.Cos(latRad)) / Math.PI) / 2.0 * n);
        return (Math.Clamp(x, 0, n - 1), Math.Clamp(y, 0, n - 1));
    }

    internal async Task<bool> IsSafeExternalUrlAsync(string url, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IPAddress.TryParse(uri.Host, out var literalIp))
        {
            return !IsPrivateOrReservedIp(literalIp);
        }

        try
        {
            var addresses = await _dnsResolver(uri.Host, cancellationToken);
            if (addresses.Length == 0)
            {
                return false;
            }

            foreach (var addr in addresses)
            {
                if (IsPrivateOrReservedIp(addr))
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsPrivateOrReservedIp(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            // 0.0.0.0/8, 10.0.0.0/8, 100.64.0.0/10 (CGNAT), 127.0.0.0/8, 169.254.0.0/16 (link-local/metadata),
            // 172.16.0.0/12, 192.168.0.0/16, 224.0.0.0/4 (multicast/reserved)
            return bytes[0] == 0 ||
                   bytes[0] == 10 ||
                   (bytes[0] == 100 && bytes[1] is >= 64 and <= 127) ||
                   bytes[0] == 127 ||
                   (bytes[0] == 169 && bytes[1] == 254) ||
                   (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168) ||
                   bytes[0] >= 224;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // ::1, fc00::/7 (ULA), fe80::/10 (link-local), ff00::/8 (multicast)
            return address.IsIPv6LinkLocal ||
                   address.IsIPv6SiteLocal ||
                   address.IsIPv6Multicast ||
                   (bytes[0] & 0xfe) == 0xfc;
        }

        return true;
    }

    private async Task<WebFileBody?> FetchCachedSafeAsync(
        string cacheKey,
        string url,
        string fallbackMimeType,
        CancellationToken cancellationToken)
    {
        var cached = await ReadCacheAsync(cacheKey, cancellationToken);
        if (cached != null)
        {
            return cached;
        }

        var body = await DownloadSafeAsync(url, fallbackMimeType, cancellationToken);
        if (body != null)
        {
            await WriteCacheAsync(cacheKey, url, body, cancellationToken);
        }

        return body;
    }

    private async Task<WebFileBody?> DownloadSafeAsync(string url, string fallbackMimeType, CancellationToken cancellationToken)
    {
        if (!await IsSafeExternalUrlAsync(url, cancellationToken))
        {
            _logger.LogWarning("Blocked unsafe webfile fetch target: {Url}", url);
            return null;
        }

        var config = _options.CurrentValue.WebFiles;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, config.TimeoutSeconds)));

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(config.UserAgent))
            {
                request.Headers.TryAddWithoutValidation("User-Agent", config.UserAgent);
            }

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            if (response.Content.Headers.ContentLength > config.MaxBytes)
            {
                return null;
            }

            using var buffer = new MemoryStream();
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var chunk = new byte[64 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
            {
                if (buffer.Length + read > config.MaxBytes)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }

            var mimeType = response.Content.Headers.ContentType?.MediaType;
            return new WebFileBody(buffer.ToArray(),
                string.IsNullOrWhiteSpace(mimeType) ? fallbackMimeType : mimeType);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "WebFileMediaResolver download failed for {Url}", url);
            return null;
        }
    }

    private async Task<WebFileBody?> ReadCacheAsync(string cacheKey, CancellationToken cancellationToken)
    {
        try
        {
            var doc = await _mongoDatabase.GetCollection<BsonDocument>(WebFileFetcher.CollectionName)
                .Find(Builders<BsonDocument>.Filter.Eq("_id", HashKey(cacheKey)))
                .FirstOrDefaultAsync(cancellationToken);
            if (doc == null)
            {
                return null;
            }

            return new WebFileBody(
                doc["Bytes"].AsBsonBinaryData.Bytes,
                doc.GetValue("MimeType", "application/octet-stream").AsString);
        }
        catch
        {
            return null;
        }
    }

    private async Task WriteCacheAsync(string cacheKey, string url, WebFileBody body, CancellationToken cancellationToken)
    {
        try
        {
            await _mongoDatabase.GetCollection<BsonDocument>(WebFileFetcher.CollectionName).ReplaceOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", HashKey(cacheKey)),
                new BsonDocument
                {
                    ["_id"] = HashKey(cacheKey),
                    ["Url"] = url,
                    ["MimeType"] = body.MimeType,
                    ["Bytes"] = new BsonBinaryData(body.Bytes),
                    ["Size"] = body.Bytes.Length,
                    ["CachedAt"] = DateTime.UtcNow
                },
                new ReplaceOptions { IsUpsert = true },
                cancellationToken);
        }
        catch
        {
            // Best-effort cache write.
        }
    }

    private static string HashKey(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
