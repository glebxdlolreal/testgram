namespace MyTelegram.Messenger.Options;

/// <summary>
/// Configuration for verifying Google and Apple OAuth ID tokens (JWKS JWT verification)
/// in <c>account.verifyEmail</c> and <c>auth.signIn</c>.
/// Bind from section <c>App:OAuth</c>.
/// </summary>
public sealed class OAuthOptions
{
    public const string SectionName = "App:OAuth";

    /// <summary>Allowed Google OAuth client IDs (expected in JWT <c>aud</c>).</summary>
    public List<string> GoogleClientIds { get; set; } = [];

    /// <summary>Allowed Apple Sign-In client IDs / bundle IDs (expected in JWT <c>aud</c>).</summary>
    public List<string> AppleClientIds { get; set; } = [];

    public string GoogleJwksUrl { get; set; } = "https://www.googleapis.com/oauth2/v3/certs";

    public string AppleJwksUrl { get; set; } = "https://appleid.apple.com/auth/keys";

    /// <summary>How long fetched JWKS documents are cached before refreshing.</summary>
    public int JwksCacheMinutes { get; set; } = 60;

    /// <summary>Allowed clock skew in seconds for <c>exp</c>/<c>nbf</c> validation.</summary>
    public int ClockSkewSeconds { get; set; } = 60;
}
