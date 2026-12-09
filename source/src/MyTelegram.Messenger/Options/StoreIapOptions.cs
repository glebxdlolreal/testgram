namespace MyTelegram.Messenger.Options;

/// <summary>
/// Configuration for Apple App Store Server API and Google Play Developer API IAP verification.
/// Bound from <c>App:StoreIap</c>. Disabled by default so unconfigured deployments reject store
/// receipts honestly with <c>PAYMENT_PROVIDER_INVALID</c>.
/// </summary>
public sealed class StoreIapOptions
{
    public const string SectionName = "App:StoreIap";

    public AppleAppStoreIapOptions Apple { get; set; } = new();
    public GooglePlayIapOptions Google { get; set; } = new();
}

public sealed class AppleAppStoreIapOptions
{
    public bool Enabled { get; set; }
    public string? BundleId { get; set; }
    public string VerifyBaseUrl { get; set; } = "https://api.storekit.itunes.apple.com";
    /// <summary>Bearer JWT for App Store Server API v1 (<c>/inApps/v1/transactions/{id}</c>).</summary>
    public string? BearerToken { get; set; }
    /// <summary>Optional legacy <c>/verifyReceipt</c> shared secret fallback.</summary>
    public string? SharedSecret { get; set; }
    public int TimeoutSeconds { get; set; } = 15;
}

public sealed class GooglePlayIapOptions
{
    public bool Enabled { get; set; }
    public string? PackageName { get; set; }
    public string ApiBaseUrl { get; set; } = "https://androidpublisher.googleapis.com";
    /// <summary>OAuth2 Bearer access token for Google Play Android Publisher v3 API.</summary>
    public string? AccessToken { get; set; }
    public int TimeoutSeconds { get; set; } = 15;
}
