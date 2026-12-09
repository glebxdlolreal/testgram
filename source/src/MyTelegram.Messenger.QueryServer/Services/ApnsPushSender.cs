using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyTelegram.Messenger;
using MyTelegram.ReadModel;

namespace MyTelegram.Messenger.QueryServer.Services;

/// <summary>
/// Sends push notifications through Apple Push Notification service (APNs HTTP/2) for devices
/// registered with token_type = 1 (APNS) or 9 (APNS VoIP). Auth uses a provider JWT (ES256)
/// signed with the .p8 Auth Key.
/// <para>The MTProto-encrypted payload is placed in <c>p</c>. Silent/background pushes use
/// <c>apns-push-type: background</c> with <c>apns-priority: 5</c> (as required by APNs);
/// non-silent alerts use <c>apns-push-type: alert</c> with <c>apns-priority: 10</c> and
/// hyphenated <c>content-available</c> / <c>mutable-content</c> keys.</para>
/// </summary>
public class ApnsPushSender : IPushApnsSender, ITransientDependency
{
    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler())
    {
        DefaultRequestVersion = new Version(2, 0),
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher
    };

    private static readonly ConcurrentDictionary<string, (string Token, DateTime ExpiresAt)> CachedProviderJwts = new();
    private static readonly SemaphoreSlim JwtGate = new(1, 1);

    private readonly IOptions<MyTelegramMessengerServerOptions> _options;
    private readonly ILogger<ApnsPushSender> _logger;
    private readonly HttpClient _http;

    [ActivatorUtilitiesConstructor]
    public ApnsPushSender(IOptions<MyTelegramMessengerServerOptions> options, ILogger<ApnsPushSender> logger)
        : this(options, logger, SharedHttp)
    {
    }

    internal ApnsPushSender(IOptions<MyTelegramMessengerServerOptions> options, ILogger<ApnsPushSender> logger, HttpClient httpClient)
    {
        _options = options;
        _logger = logger;
        _http = httpClient;
    }

    public Task<PushSendOutcome> SendAsync(IPushDeviceReadModel device, string base64Payload)
        => SendAsync(device, base64Payload, isSilent: false);

    public async Task<PushSendOutcome> SendAsync(IPushDeviceReadModel device, string base64Payload, bool isSilent)
    {
        var cfg = _options.Value.Push.Apns;
        if (!cfg.Enabled)
        {
            return PushSendOutcome.Delivered;
        }

        var providerJwt = await GetProviderJwtAsync(cfg);
        using var req = BuildRequest(device, base64Payload, cfg, providerJwt, isSilent);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(5, cfg.PushTimeoutSec)));
        using var resp = await _http.SendAsync(req, cts.Token);
        var respText = await resp.Content.ReadAsStringAsync(cts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            var isVoip = device.TokenType == PushTokenType.ApnsVoip;
            _logger.LogWarning("APNs push failed: {Status} {Body} sandbox={Sandbox} voip={Voip} token={Token}",
                (int)resp.StatusCode, respText, device.AppSandbox, isVoip, Mask(device.Token));
            // 410 Unregistered => the device token is no longer valid; signal the caller to drop it.
            // Any other non-2xx is a transient failure (logged above) and never throws.
            return (int)resp.StatusCode == 410
                ? PushSendOutcome.TokenInvalidated
                : PushSendOutcome.TransientFailure;
        }

        return PushSendOutcome.Delivered;
    }

    internal static HttpRequestMessage BuildRequest(
        IPushDeviceReadModel device,
        string base64Payload,
        PushConfig.ApnsConfig cfg,
        string providerJwt,
        bool isSilent)
    {
        var isVoip = device.TokenType == PushTokenType.ApnsVoip;
        // Sandbox vs production host is chosen by the AppSandbox flag the client set at registration.
        var host = device.AppSandbox ? "api.development.push.apple.com" : "api.push.apple.com";
        var topic = !string.IsNullOrEmpty(cfg.BundleId) ? cfg.BundleId : device.Token;
        if (isVoip && !string.IsNullOrEmpty(cfg.BundleId))
        {
            topic = cfg.BundleId + ".voip";
        }

        var url = $"https://{host}/3/device/{device.Token}";

        string pushType;
        string priority;
        Dictionary<string, object> body;

        if (isVoip)
        {
            pushType = "voip";
            priority = "10";
            body = new Dictionary<string, object>
            {
                ["p"] = base64Payload
            };
        }
        else if (isSilent)
        {
            // APNs strictly requires apns-priority: 5 whenever apns-push-type == "background".
            pushType = "background";
            priority = "5";
            body = new Dictionary<string, object>
            {
                ["aps"] = new Dictionary<string, object>
                {
                    ["content-available"] = 1
                },
                ["p"] = base64Payload
            };
        }
        else
        {
            // Non-silent alert: mutable-content triggers the iOS Notification Service Extension to
            // decrypt `p` and replace the placeholder alert before display.
            pushType = "alert";
            priority = "10";
            body = new Dictionary<string, object>
            {
                ["aps"] = new Dictionary<string, object>
                {
                    ["alert"] = new Dictionary<string, object>
                    {
                        ["loc-key"] = "LOCKED_MESSAGE"
                    },
                    ["content-available"] = 1,
                    ["mutable-content"] = 1,
                    ["sound"] = "default"
                },
                ["p"] = base64Payload
            };
        }

        var json = JsonSerializer.Serialize(body);
        var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Version = new Version(2, 0),
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("bearer", providerJwt);
        req.Headers.TryAddWithoutValidation("apns-topic", topic);
        req.Headers.TryAddWithoutValidation("apns-push-type", pushType);
        req.Headers.TryAddWithoutValidation("apns-priority", priority);
        return req;
    }

    /// <summary>Provider JWT valid up to 1h; cache and refresh ~5min before expiry.</summary>
    private async Task<string> GetProviderJwtAsync(PushConfig.ApnsConfig cfg)
    {
        var cacheKey = $"{cfg.TeamId}:{cfg.KeyId}";
        if (CachedProviderJwts.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTime.UtcNow.AddMinutes(5))
        {
            return cached.Token;
        }

        await JwtGate.WaitAsync();
        try
        {
            if (CachedProviderJwts.TryGetValue(cacheKey, out cached) && cached.ExpiresAt > DateTime.UtcNow.AddMinutes(5))
            {
                return cached.Token;
            }

            var jwt = BuildProviderJwt(cfg);
            CachedProviderJwts[cacheKey] = (jwt, DateTime.UtcNow.AddMinutes(50));
            return jwt;
        }
        finally
        {
            JwtGate.Release();
        }
    }

    internal static string BuildProviderJwt(PushConfig.ApnsConfig cfg)
    {
        var header = JsonSerializer.Serialize(new { alg = "ES256", typ = "JWT", kid = cfg.KeyId });
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload = JsonSerializer.Serialize(new
        {
            iss = cfg.TeamId,
            iat = now
        });

        var headerB64 = PushPayloadEncryptor.Base64UrlEncode(Encoding.UTF8.GetBytes(header));
        var payloadB64 = PushPayloadEncryptor.Base64UrlEncode(Encoding.UTF8.GetBytes(payload));
        var signingInput = Encoding.UTF8.GetBytes($"{headerB64}.{payloadB64}");

        using var ecdsa = ECDsa.Create();
        var keyPem = cfg.AuthKeyP8.Replace("\\n", "\n");
        // APNs Auth Keys are P-256. Accept both raw base64 and PEM-wrapped forms.
        if (keyPem.Contains("BEGIN PRIVATE KEY", StringComparison.Ordinal) ||
            keyPem.Contains("BEGIN EC PRIVATE KEY", StringComparison.Ordinal))
        {
            ecdsa.ImportFromPem(keyPem);
        }
        else
        {
            var keyBytes = Convert.FromBase64String(cfg.AuthKeyP8.Trim());
            try
            {
                ecdsa.ImportPkcs8PrivateKey(keyBytes, out _);
            }
            catch (CryptographicException)
            {
                ecdsa.ImportECPrivateKey(keyBytes, out _);
            }
        }
        var joseSig = ecdsa.SignData(signingInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var sigB64 = PushPayloadEncryptor.Base64UrlEncode(joseSig);
        return $"{headerB64}.{payloadB64}.{sigB64}";
    }

    private static string Mask(string token) =>
        string.IsNullOrEmpty(token) ? "" : token[..Math.Min(8, token.Length)] + "***";
}

public interface IPushApnsSender
{
    Task<PushSendOutcome> SendAsync(IPushDeviceReadModel device, string base64Payload);

    Task<PushSendOutcome> SendAsync(IPushDeviceReadModel device, string base64Payload, bool isSilent)
        => SendAsync(device, base64Payload);
}
