using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MyTelegram.SmsSender;

/// <summary>
/// Sends SMS verification codes via the Vonage (Nexmo) SMS API (<c>POST /sms/json</c>).
/// </summary>
public class VonageSmsSender : ISmsSender, ITransientDependency
{
    private readonly IOptionsMonitor<VonageSmsOptions> _options;
    private readonly ILogger<VonageSmsSender> _logger;
    private readonly HttpClient _httpClient;

    [ActivatorUtilitiesConstructor]
    public VonageSmsSender(
        IOptionsMonitor<VonageSmsOptions> options,
        ILogger<VonageSmsSender> logger)
        : this(options, logger, httpClient: null)
    {
    }

    internal VonageSmsSender(
        IOptionsMonitor<VonageSmsOptions> options,
        ILogger<VonageSmsSender> logger,
        HttpClient? httpClient)
    {
        _options = options;
        _logger = logger;
        _httpClient = httpClient ?? new HttpClient();
    }

    public bool Enabled => _options.CurrentValue.Enabled;

    public async Task SendAsync(SmsMessage smsMessage)
    {
        var cfg = _options.CurrentValue;
        if (!cfg.Enabled)
        {
            _logger.LogWarning("Vonage SMS sender disabled; message to {To} will not be sent", smsMessage.PhoneNumber);
            return;
        }

        ValidateOptions(cfg);

        var to = NormalizeRecipient(smsMessage.PhoneNumber);
        var from = string.IsNullOrWhiteSpace(cfg.BrandName) ? "TestGram" : cfg.BrandName.Trim();
        var endpoint = string.IsNullOrWhiteSpace(cfg.ApiBaseUrl)
            ? "https://rest.nexmo.com/sms/json"
            : cfg.ApiBaseUrl.Trim();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, cfg.TimeoutSeconds)));
        var payload = new Dictionary<string, string>
        {
            ["api_key"] = cfg.ApiKey,
            ["api_secret"] = cfg.ApiSecret,
            ["from"] = from,
            ["to"] = to,
            ["text"] = smsMessage.Text
        };

        using var content = new FormUrlEncodedContent(payload);
        using var response = await _httpClient.PostAsync(endpoint, content, cts.Token);
        var body = await response.Content.ReadAsStringAsync(cts.Token);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Vonage SMS API returned HTTP {(int)response.StatusCode}: {body}");
        }

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("messages", out var messages) &&
            messages.ValueKind == JsonValueKind.Array &&
            messages.GetArrayLength() > 0)
        {
            var first = messages[0];
            var status = first.TryGetProperty("status", out var statusEl) ? statusEl.GetString() : null;
            var messageId = first.TryGetProperty("message-id", out var idEl) ? idEl.GetString() : null;
            var errorText = first.TryGetProperty("error-text", out var errEl) ? errEl.GetString() : null;

            if (status != "0")
            {
                _logger.LogError(
                    "Vonage SMS delivery failed: To={To}, Status={Status}, Error={Error}",
                    to, status, errorText);
                throw new InvalidOperationException(
                    $"Vonage SMS API rejected message (status={status}): {errorText}");
            }

            _logger.LogInformation(
                "Vonage SMS sent successfully: To={To}, MessageId={MessageId}",
                to, messageId);
        }
    }

    internal static void ValidateOptions(VonageSmsOptions cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.ApiKey))
        {
            throw new ArgumentException("VonageSms:ApiKey cannot be empty when enabled.", nameof(cfg.ApiKey));
        }

        if (string.IsNullOrWhiteSpace(cfg.ApiSecret))
        {
            throw new ArgumentException("VonageSms:ApiSecret cannot be empty when enabled.", nameof(cfg.ApiSecret));
        }
    }

    internal static string NormalizeRecipient(string phoneNumber)
    {
        if (string.IsNullOrWhiteSpace(phoneNumber))
        {
            throw new ArgumentException("Phone number cannot be empty.", nameof(phoneNumber));
        }

        var digits = new string(phoneNumber.Where(char.IsDigit).ToArray());
        if (digits.Length == 0)
        {
            throw new ArgumentException("Phone number must contain digits.", nameof(phoneNumber));
        }

        return digits;
    }
}
