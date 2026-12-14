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
/// Sends push notifications through Firebase Cloud Messaging (FCM HTTP v1 API) for devices
/// registered with token_type = 2. Reads per-app <c>FcmCredentials</c> from <c>api_apps</c>
/// (configured in MyPortal) first, falling back to global <c>App:Push:Fcm:ServiceAccountJson</c>.
/// </summary>
public class FcmPushSender : IPushFcmSender, ITransientDependency
{
    private const string FcmScope = "https://www.googleapis.com/auth/firebase.messaging";

    private static readonly HttpClient SharedHttp = new();
    private static readonly ConcurrentDictionary<string, (string Token, DateTime ExpiresAt)> CachedTokens = new();
    private static readonly SemaphoreSlim TokenGate = new(1, 1);

    private readonly IOptions<MyTelegramMessengerServerOptions> _options;
    private readonly ILogger<FcmPushSender> _logger;
    private readonly IAppPushCredentialsProvider? _appCredentialsProvider;
    private readonly HttpClient _http;

    public FcmPushSender(IOptions<MyTelegramMessengerServerOptions> options, ILogger<FcmPushSender> logger)
        : this(options, logger, appCredentialsProvider: null, SharedHttp)
    {
    }

    [ActivatorUtilitiesConstructor]
    public FcmPushSender(
        IOptions<MyTelegramMessengerServerOptions> options,
        ILogger<FcmPushSender> logger,
        IAppPushCredentialsProvider? appCredentialsProvider)
        : this(options, logger, appCredentialsProvider, SharedHttp)
    {
    }

    internal FcmPushSender(
        IOptions<MyTelegramMessengerServerOptions> options,
        ILogger<FcmPushSender> logger,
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
        var cfg = _options.Value.Push.Fcm;

        string? serviceAccountJson = null;
        if (_appCredentialsProvider != null)
        {
            var perApp = await _appCredentialsProvider.GetForDeviceAsync(device.PermAuthKeyId);
            if (!string.IsNullOrWhiteSpace(perApp?.FcmServiceAccountJson))
            {
                serviceAccountJson = perApp.FcmServiceAccountJson;
            }
        }

        if (string.IsNullOrWhiteSpace(serviceAccountJson))
        {
            if (!cfg.Enabled)
            {
                return PushSendOutcome.MissingConfiguration;
            }

            serviceAccountJson = cfg.ServiceAccountJson;
        }

        var account = TryParseServiceAccount(serviceAccountJson);
        if (account == null)
        {
            _logger.LogWarning("Fcm push failed");
            return PushSendOutcome.MissingConfiguration;
        }

        if (string.IsNullOrEmpty(account.ProjectId))
        {
            _logger.LogWarning("Fcm push failed");
            return PushSendOutcome.MissingConfiguration;
        }

        var accessToken = await GetAccessTokenAsync(account);
        var url = $"https://fcm.googleapis.com/v1/projects/{account.ProjectId}/messages:send";

        // Data-only message: clients decrypt `p` themselves (matches GcmPushListenerService).
        var body = JsonSerializer.Serialize(new
        {
            message = new
            {
                token = device.Token,
                data = new Dictionary<string, string>
                {
                    ["p"] = base64Payload
                },
                android = new { priority = "normal" }
            }
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(5, cfg.PushTimeoutSec)));
        using var resp = await PushHttp.SendAsync(_http, req, cts.Token);
        var respText = await resp.Content.ReadAsStringAsync(cts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("Fcm push failed");
            // 404 with an UNREGISTERED error code means FCM has dropped the token; signal the
            // caller to remove it. Any other non-2xx is a transient failure and never throws.
            var isUnregistered = (int)resp.StatusCode == 404
                && IsUnregistered(respText);
            return isUnregistered
                ? PushSendOutcome.TokenInvalidated
                : PushHttp.Failure(resp);
        }

        return PushSendOutcome.Delivered;
    }

    internal static bool IsUnregistered(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement is { ValueKind: JsonValueKind.Object } root &&
                   root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
                   error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array &&
                   details.EnumerateArray().Any(d => d.ValueKind == JsonValueKind.Object &&
                       d.TryGetProperty("@type", out var type) && type.ValueEquals("type.googleapis.com/google.firebase.fcm.v1.FcmError") &&
                       d.TryGetProperty("errorCode", out var code) && code.ValueEquals("UNREGISTERED"));
        }
        catch (JsonException) { return false; }
    }

    private static FirebaseServiceAccount? TryParseServiceAccount(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            var path = raw;
            string json = raw.TrimStart().StartsWith('{') ? raw :
                File.Exists(path) ? File.ReadAllText(path) : raw;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return new FirebaseServiceAccount
            {
                ClientEmail = root.GetProperty("client_email").GetString() ?? "",
                PrivateKey = root.GetProperty("private_key").GetString() ?? "",
                ProjectId = root.TryGetProperty("project_id", out var pid) ? pid.GetString() ?? "" : ""
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<string> GetAccessTokenAsync(FirebaseServiceAccount account)
    {
        var cacheKey = $"{account.ProjectId}:{account.ClientEmail}";
        if (CachedTokens.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTime.UtcNow.AddSeconds(60))
        {
            return cached.Token;
        }

        await TokenGate.WaitAsync();
        try
        {
            if (CachedTokens.TryGetValue(cacheKey, out cached) && cached.ExpiresAt > DateTime.UtcNow.AddSeconds(60))
            {
                return cached.Token;
            }

            var jwt = BuildServiceAccountJwt(account);
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://oauth2.googleapis.com/token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                    ["assertion"] = jwt
                })
            };
            using var resp = await _http.SendAsync(req);
            var respText = await resp.Content.ReadAsStringAsync();
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(respText);
            var token = doc.RootElement.GetProperty("access_token").GetString()!;
            var expiresIn = doc.RootElement.GetProperty("expires_in").GetInt32();
            CachedTokens[cacheKey] = (token, DateTime.UtcNow.AddSeconds(expiresIn));
            return token;
        }
        finally
        {
            TokenGate.Release();
        }
    }

    /// <summary>
    /// Builds a Google OAuth2 service-account JWT assertion (RS256) per RFC 7519 / Google's spec.
    /// </summary>
    private static string BuildServiceAccountJwt(FirebaseServiceAccount account)
    {
        var header = JsonSerializer.Serialize(new { alg = "RS256", typ = "JWT" });
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload = JsonSerializer.Serialize(new
        {
            iss = account.ClientEmail,
            scope = FcmScope,
            aud = "https://oauth2.googleapis.com/token",
            iat = now,
            exp = now + 3600
        });

        var headerB64 = PushPayloadEncryptor.Base64UrlEncode(Encoding.UTF8.GetBytes(header));
        var payloadB64 = PushPayloadEncryptor.Base64UrlEncode(Encoding.UTF8.GetBytes(payload));
        var signingInput = Encoding.UTF8.GetBytes($"{headerB64}.{payloadB64}");

        using var rsa = RSA.Create();
        var keyPem = account.PrivateKey.Replace("\\n", "\n");
        rsa.ImportFromPem(keyPem);
        var signature = rsa.SignData(signingInput, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        var sigB64 = PushPayloadEncryptor.Base64UrlEncode(signature);
        return $"{headerB64}.{payloadB64}.{sigB64}";
    }

    private static string Mask(string token) =>
        string.IsNullOrEmpty(token) ? "" : token[..Math.Min(8, token.Length)] + "***";

    private sealed class FirebaseServiceAccount
    {
        public string ClientEmail { get; set; } = "";
        public string PrivateKey { get; set; } = "";
        public string? ProjectId { get; set; }
    }
}

public interface IPushFcmSender
{
    Task<PushSendOutcome> SendAsync(IPushDeviceReadModel device, string base64Payload);
}
