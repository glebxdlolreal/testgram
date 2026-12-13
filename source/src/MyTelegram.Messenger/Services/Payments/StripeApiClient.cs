using System.Net.Http.Headers;
using System.Text.Json;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;

namespace MyTelegram.Messenger.Services.Payments;

public sealed record StripePaymentIntentState(
    string Status,
    long Amount,
    string Currency,
    string? NextActionUrl = null,
    string? PaymentMethodId = null,
    string? CustomerId = null);

/// <summary>
/// Injectable Stripe REST API client supporting card tokens, Apple Pay / Google Pay tokens,
/// saved payment methods with customers, PaymentIntent amount updates (tips), and 3DS
/// <c>requires_action</c> redirect URLs. Testable via a mocked <see cref="HttpMessageHandler"/>.
/// </summary>
public interface IStripeApiClient
{
    Task<(string ClientSecret, string PaymentIntentId)> CreatePaymentIntentAsync(
        string secretKey, long amountCents, string currency, string description);

    Task<StripePaymentIntentState> GetPaymentIntentAsync(string secretKey, string paymentIntentId);

    Task UpdatePaymentIntentAmountAsync(string secretKey, string paymentIntentId, long amountCents, string currency);

    Task<string> CreateCustomerAsync(string secretKey, string description);

    Task SaveCardForFutureUsageAsync(string secretKey, string paymentIntentId, string customerId);

    Task<string> CreatePaymentMethodFromTokenAsync(string secretKey, string tokenId);

    Task<StripePaymentIntentState> ConfirmPaymentIntentAsync(
        string secretKey,
        string paymentIntentId,
        string paymentMethodId,
        string? customerId = null);

    Task<string?> GetPaymentMethodTitleAsync(string secretKey, string paymentMethodId);
}

public sealed class StripeApiClient : IStripeApiClient, ITransientDependency
{
    private static readonly HttpClient SharedHttpClient = new();
    private readonly HttpClient _http;

    public StripeApiClient() : this(httpMessageHandler: null)
    {
    }

    internal StripeApiClient(HttpMessageHandler? httpMessageHandler)
    {
        _http = httpMessageHandler != null
            ? new HttpClient(httpMessageHandler, disposeHandler: false)
            : SharedHttpClient;
    }

    public async Task<(string ClientSecret, string PaymentIntentId)> CreatePaymentIntentAsync(
        string secretKey, long amountCents, string currency, string description)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.stripe.com/v1/payment_intents");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["amount"] = StripeHelper.ToStripeAmount(amountCents, currency).ToString(),
            ["currency"] = currency.ToLowerInvariant(),
            ["description"] = description,
            ["payment_method_types[]"] = "card",
        });

        using var response = await _http.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Stripe error: {ExtractErrorMessage(root)}");
        }

        return (
            root.GetProperty("client_secret").GetString()!,
            root.GetProperty("id").GetString()!
        );
    }

    public async Task<StripePaymentIntentState> GetPaymentIntentAsync(string secretKey, string paymentIntentId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.stripe.com/v1/payment_intents/{paymentIntentId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);

        using var response = await _http.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Stripe error: {ExtractErrorMessage(root)}");
        }

        return ParseIntentState(root);
    }

    public async Task UpdatePaymentIntentAmountAsync(
        string secretKey, string paymentIntentId, long amountCents, string currency)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.stripe.com/v1/payment_intents/{paymentIntentId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["amount"] = StripeHelper.ToStripeAmount(amountCents, currency).ToString(),
        });

        using var response = await _http.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Stripe update amount error: {ExtractErrorMessage(doc.RootElement)}");
        }
    }

    public async Task<string> CreateCustomerAsync(string secretKey, string description)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.stripe.com/v1/customers");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["description"] = description
        });

        using var response = await _http.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Stripe error: {ExtractErrorMessage(doc.RootElement)}");
        }

        return doc.RootElement.GetProperty("id").GetString()!;
    }

    public async Task SaveCardForFutureUsageAsync(string secretKey, string paymentIntentId, string customerId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.stripe.com/v1/payment_intents/{paymentIntentId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["customer"] = customerId,
            ["setup_future_usage"] = "off_session",
        });

        using var response = await _http.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Stripe error: {ExtractErrorMessage(doc.RootElement)}");
        }
    }

    public async Task<string> CreatePaymentMethodFromTokenAsync(string secretKey, string tokenId)
    {
        if (tokenId.StartsWith("pm_", StringComparison.Ordinal))
        {
            return tokenId;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.stripe.com/v1/payment_methods");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["type"] = "card",
            ["card[token]"] = tokenId,
        });

        using var response = await _http.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Stripe error: {ExtractErrorMessage(doc.RootElement)}");
        }

        return doc.RootElement.GetProperty("id").GetString()!;
    }

    public async Task<StripePaymentIntentState> ConfirmPaymentIntentAsync(
        string secretKey,
        string paymentIntentId,
        string paymentMethodId,
        string? customerId = null)
    {
        if (!string.IsNullOrWhiteSpace(customerId))
        {
            using var attachReq = new HttpRequestMessage(HttpMethod.Post, $"https://api.stripe.com/v1/payment_intents/{paymentIntentId}");
            attachReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);
            attachReq.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["customer"] = customerId
            });
            using var attachResp = await _http.SendAsync(attachReq);
            if (!attachResp.IsSuccessStatusCode)
            {
                var attachJson = await attachResp.Content.ReadAsStringAsync();
                using var attachDoc = JsonDocument.Parse(attachJson);
                throw new InvalidOperationException($"Stripe attach customer error: {ExtractErrorMessage(attachDoc.RootElement)}");
            }
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.stripe.com/v1/payment_intents/{paymentIntentId}/confirm");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["payment_method"] = paymentMethodId
        });

        using var response = await _http.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Stripe confirm error: {ExtractErrorMessage(root)}");
        }

        var state = ParseIntentState(root);
        return state with { PaymentMethodId = state.PaymentMethodId ?? paymentMethodId };
    }

    public async Task<string?> GetPaymentMethodTitleAsync(string secretKey, string paymentMethodId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.stripe.com/v1/payment_methods/{paymentMethodId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);

        using var response = await _http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (!doc.RootElement.TryGetProperty("card", out var card))
        {
            return null;
        }

        var brand = card.TryGetProperty("brand", out var b) ? b.GetString() ?? "Card" : "Card";
        var last4 = card.TryGetProperty("last4", out var l) ? l.GetString() ?? "????" : "????";
        return brand.Length > 0
            ? $"{char.ToUpperInvariant(brand[0])}{brand[1..]} •••• {last4}"
            : $"Card •••• {last4}";
    }

    /// <summary>
    /// Extracts a Stripe token or PaymentMethod id from card, Apple Pay, or Google Pay credentials.
    /// </summary>
    public static (string? TokenOrPmId, bool SaveCard) ExtractTokenFromCredentials(IInputPaymentCredentials? credentials)
    {
        switch (credentials)
        {
            case TInputPaymentCredentials card:
                return (ExtractTokenFromJson(card.Data?.Data), card.Save);
            case TInputPaymentCredentialsApplePay applePay:
                return (ExtractTokenFromJson(applePay.PaymentData?.Data), false);
            case TInputPaymentCredentialsGooglePay googlePay:
                return (ExtractTokenFromJson(googlePay.PaymentToken?.Data), false);
            default:
                return (null, false);
        }
    }

    internal static string? ExtractTokenFromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            return ExtractTokenFromElement(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ExtractTokenFromElement(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.String)
        {
            var str = el.GetString()?.Trim();
            if (string.IsNullOrEmpty(str)) return null;
            if (str.StartsWith('{'))
            {
                return ExtractTokenFromJson(str);
            }

            if (str.StartsWith("tok_", StringComparison.Ordinal) || str.StartsWith("pm_", StringComparison.Ordinal))
            {
                return str;
            }

            return null;
        }

        if (el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (el.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
        {
            var id = idProp.GetString();
            if (!string.IsNullOrWhiteSpace(id))
            {
                return id;
            }
        }

        if (el.TryGetProperty("stripeToken", out var stripeToken) && stripeToken.ValueKind == JsonValueKind.String)
        {
            var t = stripeToken.GetString();
            if (!string.IsNullOrWhiteSpace(t))
            {
                return t;
            }
        }

        if (el.TryGetProperty("token", out var tokenProp))
        {
            var nested = ExtractTokenFromElement(tokenProp);
            if (!string.IsNullOrWhiteSpace(nested))
            {
                return nested;
            }
        }

        if (el.TryGetProperty("paymentData", out var paymentDataProp))
        {
            var nested = ExtractTokenFromElement(paymentDataProp);
            if (!string.IsNullOrWhiteSpace(nested))
            {
                return nested;
            }
        }

        if (el.TryGetProperty("paymentMethodData", out var pmd) &&
            pmd.ValueKind == JsonValueKind.Object &&
            pmd.TryGetProperty("tokenizationData", out var td) &&
            td.ValueKind == JsonValueKind.Object &&
            td.TryGetProperty("token", out var gpayToken))
        {
            var nested = ExtractTokenFromElement(gpayToken);
            if (!string.IsNullOrWhiteSpace(nested))
            {
                return nested;
            }
        }

        return null;
    }

    private static StripePaymentIntentState ParseIntentState(JsonElement root)
    {
        var status = root.TryGetProperty("status", out var s) ? s.GetString() ?? string.Empty : string.Empty;
        var amount = root.TryGetProperty("amount", out var a) && a.TryGetInt64(out var av) ? av : 0L;
        var currency = root.TryGetProperty("currency", out var c) ? c.GetString() ?? string.Empty : string.Empty;
        string? paymentMethodId = root.TryGetProperty("payment_method", out var pm) && pm.ValueKind == JsonValueKind.String
            ? pm.GetString()
            : null;
        string? nextActionUrl = null;

        if (root.TryGetProperty("next_action", out var nextAction) && nextAction.ValueKind == JsonValueKind.Object)
        {
            if (nextAction.TryGetProperty("redirect_to_url", out var redirect) &&
                redirect.ValueKind == JsonValueKind.Object &&
                redirect.TryGetProperty("url", out var urlProp) &&
                urlProp.ValueKind == JsonValueKind.String)
            {
                nextActionUrl = urlProp.GetString();
            }
            else if (nextAction.TryGetProperty("use_stripe_sdk", out var sdk) &&
                     sdk.ValueKind == JsonValueKind.Object &&
                     sdk.TryGetProperty("stripe_js", out var stripeJsProp) &&
                     stripeJsProp.ValueKind == JsonValueKind.String)
            {
                nextActionUrl = stripeJsProp.GetString();
            }
        }

        var customerId = root.TryGetProperty("customer", out var customer) && customer.ValueKind == JsonValueKind.String
            ? customer.GetString() : null;
        return new StripePaymentIntentState(status, amount, currency, nextActionUrl, paymentMethodId, customerId);
    }

    private static string ExtractErrorMessage(JsonElement root)
    {
        if (root.TryGetProperty("error", out var err) &&
            err.ValueKind == JsonValueKind.Object &&
            err.TryGetProperty("message", out var msg) &&
            msg.ValueKind == JsonValueKind.String)
        {
            return msg.GetString()!;
        }

        return "Unknown Stripe error";
    }
}
