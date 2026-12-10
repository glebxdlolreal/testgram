namespace MyTelegram.Messenger.Options;

/// <summary>
/// Configuration for SSRF-safe webpage preview scraping, Instant View generation, and caching.
/// Bound from section <c>App:WebPages</c>.
/// </summary>
public class WebPageOptions
{
    public const string SectionName = "App:WebPages";

    /// <summary>Whether server-side webpage preview fetching is enabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Per-request HTTP fetch timeout in seconds.</summary>
    public int TimeoutSeconds { get; set; } = 10;

    /// <summary>Maximum HTML/text response body size in bytes.</summary>
    public int MaxBodyBytes { get; set; } = 2 * 1024 * 1024;

    /// <summary>Maximum preview image download size in bytes.</summary>
    public int MaxPhotoBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>How long scraped webpage previews remain cached in MongoDB (<c>web_pages</c>), in seconds.</summary>
    public int CacheSeconds { get; set; } = 3600;

    /// <summary>HTTP User-Agent sent when fetching webpage metadata and preview images.</summary>
    public string UserAgent { get; set; } = "TelegramBot (like TwitterBot)";

    /// <summary>
    /// Allows fetching private/loopback/link-local IP addresses. Must remain <c>false</c> in production
    /// to prevent SSRF attacks; only enable in controlled test environments.
    /// </summary>
    public bool AllowPrivateIps { get; set; }

    /// <summary>Maximum number of HTTP redirects followed per fetch.</summary>
    public int MaxRedirects { get; set; } = 5;

    /// <summary>
    /// Brand / site name advertised on internal link previews (e.g. <c>Testgram</c>).
    /// Bound from <c>App:WebPages:SiteName</c> (in docker-compose defaults to <c>Portal__BrandName</c> / <c>Testgram</c>).
    /// </summary>
    public string SiteName { get; set; } = "Testgram";
}
