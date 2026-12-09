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
/// Sends push notifications through Huawei Mobile Services Push Kit (token_type = 13).
/// </summary>
public class HmsPushSender : IPushHmsSender, ITransientDependency
{
    private const string OAuthUrl = "https://oauth-login.cloud.huawei.com/oauth2/v3/token";
    private const string InvalidTokenCode = "80300007";

    private static readonly HttpClient SharedHttp = new();
    private static readonly ConcurrentDictionary<string, (string Token, DateTime ExpiresAt)> CachedTokens = new();
    private static readonly SemaphoreSlim TokenGate = new(1, 1);

    private readonly IOptions<MyTelegramMessengerServerOptions> _options;
    private readonly ILogger<HmsPushSender> _logger;
    private readonly HttpClient _http;

    [ActivatorUtilitiesConstructor]
    public HmsPushSender(IOptions<MyTelegramMessengerServerOptions> options, ILogger<HmsPushSender> logger)
        : this(options, logger, SharedHttp)
    {
    }

    internal HmsPushSender(IOptions<MyTelegramMessengerServerOptions> options, ILogger<HmsPushSender> logger, HttpClient httpClient)
    {
        _options = options;
        _logger = logger;
        _http = httpClient;
    }

    public async Task<PushSendOutcome> SendAsync(IPushDeviceReadModel device, string base64Payload)
    {
        var cfg = _options.Value.Push.Hms;
        if (!cfg.Enabled)
        {
            return PushSendOutcome.Delivered;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(5, cfg.PushTimeoutSec)));
            var accessToken = await GetAccessTokenAsync(cfg, cts.Token);
            var url = $"https://push-api.cloud.huawei.com/v1/{Uri.EscapeDataString(cfg.AppId)}/messages:send";

            var dataJson = JsonSerializer.Serialize(new Dictionary<string, string> { ["p"] = base64Payload });
            var body = JsonSerializer.Serialize(new
            {
                validate_only = false,
                message = new
                {
                    data = dataJson,
                    token = new[] { device.Token },
                    android = new
                    {
                        urgency = device.NoMuted ? "HIGH" : "NORMAL"
                    }
                }
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var resp = await _http.SendAsync(req, cts.Token);
            var respText = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("HMS push HTTP error: {Status} {Body} token={Token}",
                    (int)resp.StatusCode, respText, Mask(device.Token));
                return PushSendOutcome.TransientFailure;
            }

            // HMS returns HTTP 200 with a JSON status code ("80000000" = success, "80300007" = invalid token).
            if (!string.IsNullOrWhiteSpace(respText))
            {
                try
                {
                    using var doc = JsonDocument.Parse(respText);
                    if (doc.RootElement.TryGetProperty("code", out var codeEl))
                    {
                        var code = codeEl.GetString();
                        if (string.Equals(code, InvalidTokenCode, StringComparison.Ordinal))
                        {
                            return PushSendOutcome.TokenInvalidated;
                        }

                        if (!string.IsNullOrEmpty(code) && !string.Equals(code, "80000000", StringComparison.Ordinal))
                        {
                            _logger.LogWarning("HMS push rejected: code={Code} body={Body} token={Token}",
                                code, respText, Mask(device.Token));
                            return PushSendOutcome.TransientFailure;
                        }
                    }
                }
                catch (JsonException)
                {
                    // Non-JSON 200 response: treat as delivered.
                }
            }

            return PushSendOutcome.Delivered;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "HMS push error for token={Token}", Mask(device.Token));
            return PushSendOutcome.TransientFailure;
        }
    }

    private async Task<string> GetAccessTokenAsync(PushConfig.HmsConfig cfg, CancellationToken cancellationToken)
    {
        var cacheKey = $"{cfg.ClientId}:{cfg.AppId}";
        if (CachedTokens.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTime.UtcNow.AddSeconds(60))
        {
            return cached.Token;
        }

        await TokenGate.WaitAsync(cancellationToken);
        try
        {
            if (CachedTokens.TryGetValue(cacheKey, out cached) && cached.ExpiresAt > DateTime.UtcNow.AddSeconds(60))
            {
                return cached.Token;
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, OAuthUrl)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = cfg.ClientId,
                    ["client_secret"] = cfg.ClientSecret
                })
            };

            using var resp = await _http.SendAsync(req, cancellationToken);
            var respText = await resp.Content.ReadAsStringAsync(cancellationToken);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(respText);
            var token = doc.RootElement.GetProperty("access_token").GetString()!;
            var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;
            CachedTokens[cacheKey] = (token, DateTime.UtcNow.AddSeconds(expiresIn));
            return token;
        }
        finally
        {
            TokenGate.Release();
        }
    }

    private static string Mask(string token) =>
        string.IsNullOrEmpty(token) ? "" : token[..Math.Min(8, token.Length)] + "***";
}

public interface IPushHmsSender
{
    Task<PushSendOutcome> SendAsync(IPushDeviceReadModel device, string base64Payload);
}
