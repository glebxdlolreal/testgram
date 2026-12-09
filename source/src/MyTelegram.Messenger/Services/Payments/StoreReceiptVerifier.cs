using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using JsonSerializer = System.Text.Json.JsonSerializer;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Options;

namespace MyTelegram.Messenger.Services.Payments;

public sealed record StoreReceiptVerificationResult(
    bool IsVerified,
    bool IsConfigured,
    string? TransactionId,
    string? ProductId,
    string? Error = null);

/// <summary>
/// Verifies Apple App Store Server API and Google Play Developer API receipts using configurable
/// <see cref="StoreIapOptions"/> and claims verified transaction IDs against replay attacks.
/// </summary>
public interface IStoreReceiptVerifier
{
    Task<StoreReceiptVerificationResult> VerifyAppleAsync(
        ReadOnlyMemory<byte> receipt,
        CancellationToken cancellationToken = default);

    Task<StoreReceiptVerificationResult> VerifyGooglePlayAsync(
        string receiptJson,
        bool? isSubscriptionHint = null,
        CancellationToken cancellationToken = default);

    Task<bool> TryClaimTransactionAsync(
        IMongoDatabase mongoDatabase,
        string platform,
        string transactionId,
        long userId,
        string? productId);
}

public sealed class StoreReceiptVerifier : IStoreReceiptVerifier, ITransientDependency
{
    public const string ClaimedTransactionsCollection = "store-iap-transactions";

    private static readonly HttpClient SharedHttpClient = new();

    private readonly IOptions<StoreIapOptions> _options;
    private readonly HttpClient _httpClient;
    private readonly ILogger<StoreReceiptVerifier>? _logger;

    public StoreReceiptVerifier(
        IOptions<StoreIapOptions> options,
        ILogger<StoreReceiptVerifier>? logger = null)
        : this(options, httpMessageHandler: null, logger)
    {
    }

    internal StoreReceiptVerifier(
        IOptions<StoreIapOptions> options,
        HttpMessageHandler? httpMessageHandler,
        ILogger<StoreReceiptVerifier>? logger = null)
    {
        _options = options;
        _logger = logger;
        _httpClient = httpMessageHandler != null
            ? new HttpClient(httpMessageHandler, disposeHandler: false)
            : SharedHttpClient;
    }

    public async Task<StoreReceiptVerificationResult> VerifyAppleAsync(
        ReadOnlyMemory<byte> receipt,
        CancellationToken cancellationToken = default)
    {
        var cfg = _options.Value.Apple;
        if (!cfg.Enabled ||
            (string.IsNullOrWhiteSpace(cfg.BearerToken) && string.IsNullOrWhiteSpace(cfg.SharedSecret)))
        {
            return new StoreReceiptVerificationResult(false, IsConfigured: false, null, null, "Apple IAP not configured");
        }

        if (receipt.Length == 0)
        {
            return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, "Empty receipt");
        }

        var baseUrl = (cfg.VerifyBaseUrl ?? "https://api.storekit.itunes.apple.com").TrimEnd('/');
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, cfg.TimeoutSeconds)));

        var transactionId = TryExtractAppleTransactionId(receipt);
        if (!string.IsNullOrWhiteSpace(cfg.BearerToken) && !string.IsNullOrWhiteSpace(transactionId))
        {
            var url = $"{baseUrl}/inApps/v1/transactions/{Uri.EscapeDataString(transactionId)}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.BearerToken);

            HttpResponseMessage resp;
            try
            {
                resp = await _httpClient.SendAsync(req, cts.Token);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Apple App Store Server API call failed for transaction {TransactionId}", transactionId);
                return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, ex.Message);
            }

            using (resp)
            {
                if (!resp.IsSuccessStatusCode)
                {
                    return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, $"HTTP {(int)resp.StatusCode}");
                }

                var body = await resp.Content.ReadAsStringAsync(cts.Token);
                return ParseAppleServerApiTransaction(body, cfg.BundleId);
            }
        }

        if (!string.IsNullOrWhiteSpace(cfg.SharedSecret))
        {
            var payload = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["receipt-data"] = Convert.ToBase64String(receipt.Span),
                ["password"] = cfg.SharedSecret,
                ["exclude-old-transactions"] = true
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/verifyReceipt")
            {
                Content = new StringContent(payload, Encoding.UTF8, new MediaTypeHeaderValue("application/json"))
            };

            HttpResponseMessage resp;
            try
            {
                resp = await _httpClient.SendAsync(req, cts.Token);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Apple verifyReceipt call failed");
                return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, ex.Message);
            }

            using (resp)
            {
                if (!resp.IsSuccessStatusCode)
                {
                    return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, $"HTTP {(int)resp.StatusCode}");
                }

                var body = await resp.Content.ReadAsStringAsync(cts.Token);
                return ParseAppleLegacyVerifyReceipt(body, cfg.BundleId);
            }
        }

        return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, "No Apple transaction id in receipt");
    }

    public async Task<StoreReceiptVerificationResult> VerifyGooglePlayAsync(
        string receiptJson,
        bool? isSubscriptionHint = null,
        CancellationToken cancellationToken = default)
    {
        var cfg = _options.Value.Google;
        if (!cfg.Enabled ||
            string.IsNullOrWhiteSpace(cfg.PackageName) ||
            string.IsNullOrWhiteSpace(cfg.AccessToken))
        {
            return new StoreReceiptVerificationResult(false, IsConfigured: false, null, null, "Google Play IAP not configured");
        }

        if (string.IsNullOrWhiteSpace(receiptJson))
        {
            return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, "Empty receipt");
        }

        string? purchaseToken;
        string? productId;
        string? receiptPackage;
        bool isSubscription;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, "Invalid receipt JSON");
            }

            purchaseToken = TryGetString(root, "purchaseToken") ?? TryGetString(root, "token");
            productId = TryGetString(root, "productId");
            receiptPackage = TryGetString(root, "packageName");
            var autoRenewing = root.TryGetProperty("autoRenewing", out var ar) && ar.ValueKind == JsonValueKind.True;
            isSubscription = isSubscriptionHint ?? autoRenewing;
        }
        catch (JsonException ex)
        {
            return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, ex.Message);
        }

        if (string.IsNullOrWhiteSpace(purchaseToken) || string.IsNullOrWhiteSpace(productId))
        {
            return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, "Missing purchaseToken or productId");
        }

        if (!string.IsNullOrWhiteSpace(receiptPackage) &&
            !string.Equals(receiptPackage, cfg.PackageName, StringComparison.Ordinal))
        {
            return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, "Package name mismatch");
        }

        var baseUrl = (cfg.ApiBaseUrl ?? "https://androidpublisher.googleapis.com").TrimEnd('/');
        var kind = isSubscription ? "subscriptions" : "products";
        var url =
            $"{baseUrl}/androidpublisher/v3/applications/{Uri.EscapeDataString(cfg.PackageName!)}/purchases/{kind}/{Uri.EscapeDataString(productId!)}/tokens/{Uri.EscapeDataString(purchaseToken!)}";

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, cfg.TimeoutSeconds)));

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.AccessToken);

        HttpResponseMessage resp;
        try
        {
            resp = await _httpClient.SendAsync(req, cts.Token);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Google Play Developer API call failed for product {ProductId}", productId);
            return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, ex.Message);
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, $"HTTP {(int)resp.StatusCode}");
            }

            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var orderId = TryGetString(root, "orderId") ?? purchaseToken;

                if (isSubscription)
                {
                    // paymentState: 1 = Payment received, 2 = Free trial; or expiryTimeMillis in the future without cancelReason.
                    var hasPaymentState = root.TryGetProperty("paymentState", out var ps) && ps.TryGetInt32(out var psVal) && psVal is 1 or 2;
                    var hasValidExpiry = root.TryGetProperty("expiryTimeMillis", out var exp) &&
                                         long.TryParse(exp.ValueKind == JsonValueKind.String ? exp.GetString() : exp.GetRawText(), out var expMs) &&
                                         expMs > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (!hasPaymentState && !hasValidExpiry)
                    {
                        return new StoreReceiptVerificationResult(false, IsConfigured: true, null, productId, "Subscription not active");
                    }

                    return new StoreReceiptVerificationResult(true, IsConfigured: true, orderId, productId);
                }
                else
                {
                    // purchaseState: 0 = Purchased, 1 = Canceled, 2 = Pending
                    if (!root.TryGetProperty("purchaseState", out var stateEl) ||
                        !stateEl.TryGetInt32(out var purchaseState) ||
                        purchaseState != 0)
                    {
                        return new StoreReceiptVerificationResult(false, IsConfigured: true, null, productId, "Purchase not completed");
                    }

                    return new StoreReceiptVerificationResult(true, IsConfigured: true, orderId, productId);
                }
            }
            catch (JsonException ex)
            {
                return new StoreReceiptVerificationResult(false, IsConfigured: true, null, productId, ex.Message);
            }
        }
    }

    public async Task<bool> TryClaimTransactionAsync(
        IMongoDatabase mongoDatabase,
        string platform,
        string transactionId,
        long userId,
        string? productId)
    {
        var collection = mongoDatabase.GetCollection<BsonDocument>(ClaimedTransactionsCollection);
        var id = $"{platform}:{transactionId}";
        try
        {
            await collection.InsertOneAsync(new BsonDocument
            {
                ["_id"] = id,
                ["Platform"] = platform,
                ["TransactionId"] = transactionId,
                ["UserId"] = userId,
                ["ProductId"] = productId ?? string.Empty,
                ["Date"] = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });
            return true;
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    private static string? TryExtractAppleTransactionId(ReadOnlyMemory<byte> receipt)
    {
        try
        {
            var text = Encoding.UTF8.GetString(receipt.Span).Trim();
            if (text.StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                return TryGetString(root, "transactionId")
                    ?? TryGetString(root, "originalTransactionId")
                    ?? TryGetString(root, "transaction_id");
            }

            // Plain numeric Apple StoreKit 2 transactionId passed directly as UTF-8 bytes.
            if (text.Length is >= 6 and <= 64 && text.All(char.IsAsciiDigit))
            {
                return text;
            }
        }
        catch
        {
            // Opaque binary receipt.
        }

        return null;
    }

    private static StoreReceiptVerificationResult ParseAppleServerApiTransaction(string responseJson, string? expectedBundleId)
    {
        try
        {
            using var outer = JsonDocument.Parse(responseJson);
            var root = outer.RootElement;

            JsonElement txPayload = root;
            JsonDocument? jwsDoc = null;
            if (root.TryGetProperty("signedTransactionInfo", out var jwsEl) && jwsEl.ValueKind == JsonValueKind.String)
            {
                var decoded = DecodeJwsPayload(jwsEl.GetString()!);
                if (decoded == null)
                {
                    return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, "Malformed JWS payload");
                }

                jwsDoc = JsonDocument.Parse(decoded);
                txPayload = jwsDoc.RootElement;
            }

            using (jwsDoc)
            {
                if (txPayload.TryGetProperty("revocationDate", out var rev) &&
                    rev.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                {
                    return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, "Transaction revoked");
                }

                var bundleId = TryGetString(txPayload, "bundleId");
                if (!string.IsNullOrWhiteSpace(expectedBundleId) &&
                    !string.Equals(bundleId, expectedBundleId, StringComparison.Ordinal))
                {
                    return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, "Bundle ID mismatch");
                }

                var txId = TryGetString(txPayload, "transactionId") ?? TryGetString(txPayload, "originalTransactionId");
                var productId = TryGetString(txPayload, "productId");
                if (string.IsNullOrWhiteSpace(txId))
                {
                    return new StoreReceiptVerificationResult(false, IsConfigured: true, null, productId, "Missing transactionId");
                }

                return new StoreReceiptVerificationResult(true, IsConfigured: true, txId, productId);
            }
        }
        catch (JsonException ex)
        {
            return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, ex.Message);
        }
    }

    private static StoreReceiptVerificationResult ParseAppleLegacyVerifyReceipt(string responseJson, string? expectedBundleId)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("status", out var statusEl) || !statusEl.TryGetInt32(out var status) || status != 0)
            {
                return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, "Apple verifyReceipt rejected");
            }

            if (root.TryGetProperty("receipt", out var receiptEl) && receiptEl.ValueKind == JsonValueKind.Object)
            {
                var bundleId = TryGetString(receiptEl, "bundle_id");
                if (!string.IsNullOrWhiteSpace(expectedBundleId) &&
                    !string.Equals(bundleId, expectedBundleId, StringComparison.Ordinal))
                {
                    return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, "Bundle ID mismatch");
                }

                if (receiptEl.TryGetProperty("in_app", out var inApp) && inApp.ValueKind == JsonValueKind.Array && inApp.GetArrayLength() > 0)
                {
                    var latest = inApp[inApp.GetArrayLength() - 1];
                    var txId = TryGetString(latest, "transaction_id");
                    var productId = TryGetString(latest, "product_id");
                    if (!string.IsNullOrWhiteSpace(txId))
                    {
                        return new StoreReceiptVerificationResult(true, IsConfigured: true, txId, productId);
                    }
                }
            }

            if (root.TryGetProperty("latest_receipt_info", out var latestArr) &&
                latestArr.ValueKind == JsonValueKind.Array && latestArr.GetArrayLength() > 0)
            {
                var latest = latestArr[0];
                var txId = TryGetString(latest, "transaction_id");
                var productId = TryGetString(latest, "product_id");
                if (!string.IsNullOrWhiteSpace(txId))
                {
                    return new StoreReceiptVerificationResult(true, IsConfigured: true, txId, productId);
                }
            }

            return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, "No in_app transaction in receipt");
        }
        catch (JsonException ex)
        {
            return new StoreReceiptVerificationResult(false, IsConfigured: true, null, null, ex.Message);
        }
    }

    private static string? DecodeJwsPayload(string jws)
    {
        var parts = jws.Split('.');
        if (parts.Length != 3)
        {
            return null;
        }

        var payload = parts[1].Replace('-', '+').Replace('_', '/');
        switch (payload.Length % 4)
        {
            case 2: payload += "=="; break;
            case 3: payload += "="; break;
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(payload));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string? TryGetString(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null
        };
    }
}
