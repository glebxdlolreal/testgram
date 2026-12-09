using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyTelegram.Messenger;
using MyTelegram.ReadModel;

namespace MyTelegram.Messenger.QueryServer.Services;

/// <summary>
/// Sends raw push notifications through Windows Push Notification Services (WNS, token_type = 8).
/// Reads per-app <c>WnsCredentials</c> from <c>api_apps</c> (MyPortal) first, falling back to
/// global <c>App:Push:Wns</c>. Validates channel URI host against <c>*.notify.windows.com</c>.
/// </summary>
public class WnsPushSender : IPushWnsSender, ITransientDependency
{
    private const string OAuthUrl = "https://login.live.com/accesstoken.srf";

    private static readonly HttpClient SharedHttp = new();
    private static readonly ConcurrentDictionary<string, (string Token, DateTime ExpiresAt)> CachedTokens = new();
    private static readonly SemaphoreSlim TokenGate = new(1, 1);

    private readonly IOptions<MyTelegramMessengerServerOptions> _options;
    private readonly ILogger<WnsPushSender> _logger;
    private readonly IAppPushCredentialsProvider? _appCredentialsProvider;
    private readonly HttpClient _http;

    public WnsPushSender(IOptions<MyTelegramMessengerServerOptions> options, ILogger<WnsPushSender> logger)
        : this(options, logger, appCredentialsProvider: null, SharedHttp)
    {
    }

    [ActivatorUtilitiesConstructor]
    public WnsPushSender(
        IOptions<MyTelegramMessengerServerOptions> options,
        ILogger<WnsPushSender> logger,
        IAppPushCredentialsProvider? appCredentialsProvider)
        : this(options, logger, appCredentialsProvider, SharedHttp)
    {
    }

    internal WnsPushSender(
        IOptions<MyTelegramMessengerServerOptions> options,
        ILogger<WnsPushSender> logger,
        IAppPushCredentialsProvider? appCredentialsProvider,
        HttpClient httpClient)
    {
        _options = options;
        _logger = logger;
        _appCredentialsProvider = appCredentialsProvider;
        _http = httpClient;
    }

    public async Task<PushSendOutcome> SendAsync(IPushDeviceReadModel device, string base64Payload)
    {
        var cfg = _options.Value.Push.Wns;

        string? packageSid = null;
        string? clientSecret = null;
        if (_appCredentialsProvider != null)
        {
            var perApp = await _appCredentialsProvider.GetForDeviceAsync(device.PermAuthKeyId);
            if (perApp?.Wns != null)
            {
                packageSid = perApp.Wns.PackageSid;
                clientSecret = perApp.Wns.ClientSecret;
            }
        }

        if (string.IsNullOrWhiteSpace(packageSid) || string.IsNullOrWhiteSpace(clientSecret))
        {
            if (!cfg.Enabled)
            {
                return PushSendOutcome.Delivered;
            }

            packageSid = cfg.PackageSid;
            clientSecret = cfg.ClientSecret;
        }

        if (!IsValidWnsChannelUri(device.Token, out var channelUri))
        {
            _logger.LogWarning("Rejected invalid WNS channel URI for permAuthKeyId={PermAuthKeyId}", device.PermAuthKeyId);
            return PushSendOutcome.TokenInvalidated;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(5, cfg.PushTimeoutSec)));
            var accessToken = await GetAccessTokenAsync(packageSid, clientSecret, cts.Token);

            var payloadBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { p = base64Payload }));
            using var req = new HttpRequestMessage(HttpMethod.Post, channelUri)
            {
                Content = new ByteArrayContent(payloadBytes)
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            req.Headers.TryAddWithoutValidation("X-WNS-Type", "wns/raw");
            req.Headers.TryAddWithoutValidation("X-WNS-Cache-Policy", "cache");

            using var resp = await _http.SendAsync(req, cts.Token);
            var respText = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                var status = (int)resp.StatusCode;
                _logger.LogWarning("WNS push failed: {Status} {Body} host={Host}", status, respText, channelUri.Host);
                return status is 404 or 410
                    ? PushSendOutcome.TokenInvalidated
                    : PushSendOutcome.TransientFailure;
            }

            return PushSendOutcome.Delivered;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "WNS push error for host={Host}", channelUri.Host);
            return PushSendOutcome.TransientFailure;
        }
    }

    internal static bool IsValidWnsChannelUri(string token, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(token, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = parsed.Host;
        if (!host.EndsWith(".notify.windows.com", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(host, "notify.windows.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    private async Task<string> GetAccessTokenAsync(string packageSid, string clientSecret, CancellationToken cancellationToken)
    {
        if (CachedTokens.TryGetValue(packageSid, out var cached) && cached.ExpiresAt > DateTime.UtcNow.AddSeconds(60))
        {
            return cached.Token;
        }

        await TokenGate.WaitAsync(cancellationToken);
        try
        {
            if (CachedTokens.TryGetValue(packageSid, out cached) && cached.ExpiresAt > DateTime.UtcNow.AddSeconds(60))
            {
                return cached.Token;
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, OAuthUrl)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = packageSid,
                    ["client_secret"] = clientSecret,
                    ["scope"] = "notify.windows.com"
                })
            };

            using var resp = await _http.SendAsync(req, cancellationToken);
            var respText = await resp.Content.ReadAsStringAsync(cancellationToken);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(respText);
            var token = doc.RootElement.GetProperty("access_token").GetString()!;
            var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;
            CachedTokens[packageSid] = (token, DateTime.UtcNow.AddSeconds(expiresIn));
            return token;
        }
        finally
        {
            TokenGate.Release();
        }
    }
}

public interface IPushWnsSender
{
    Task<PushSendOutcome> SendAsync(IPushDeviceReadModel device, string base64Payload);
}
