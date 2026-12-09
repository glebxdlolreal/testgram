using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyTelegram.Messenger.Options;

namespace MyTelegram.Messenger.Services.Auth;

public sealed record OAuthVerifiedIdentity(
    string Provider,
    string Subject,
    string Email,
    bool EmailVerified);

public interface IOAuthIdTokenVerifier
{
    Task<OAuthVerifiedIdentity?> VerifyGoogleIdTokenAsync(string idToken, CancellationToken cancellationToken = default);
    Task<OAuthVerifiedIdentity?> VerifyAppleIdTokenAsync(string idToken, CancellationToken cancellationToken = default);
}

public interface IJwksProvider
{
    Task<string> GetJwksJsonAsync(string jwksUrl, bool forceRefresh = false, CancellationToken cancellationToken = default);
}

public sealed class HttpJwksProvider : IJwksProvider, ISingletonDependency, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly IOptionsMonitor<OAuthOptions> _options;
    private readonly ConcurrentDictionary<string, (string Json, DateTime FetchedAtUtc)> _cache = new(StringComparer.Ordinal);
    private readonly bool _ownsClient;

    public HttpJwksProvider(IOptionsMonitor<OAuthOptions> options)
        : this(options, handler: null)
    {
    }

    internal HttpJwksProvider(IOptionsMonitor<OAuthOptions> options, HttpMessageHandler? handler)
    {
        _options = options;
        if (handler != null)
        {
            _httpClient = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(10) };
            _ownsClient = true;
        }
        else
        {
            _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            _ownsClient = true;
        }
    }

    public async Task<string> GetJwksJsonAsync(string jwksUrl, bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        var cacheTtl = TimeSpan.FromMinutes(Math.Max(1, _options.CurrentValue.JwksCacheMinutes));
        if (!forceRefresh &&
            _cache.TryGetValue(jwksUrl, out var cached) &&
            DateTime.UtcNow - cached.FetchedAtUtc < cacheTtl)
        {
            return cached.Json;
        }

        using var response = await _httpClient.GetAsync(jwksUrl, cancellationToken);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        _cache[jwksUrl] = (json, DateTime.UtcNow);
        return json;
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }
}

/// <summary>
/// Verifies Google and Apple OpenID Connect ID tokens (JWT) using real JWKS cryptographic signature validation,
/// issuer checks, audience checks against <see cref="OAuthOptions"/>, and <c>exp</c>/<c>nbf</c> lifetime checks.
/// </summary>
public sealed class OAuthIdTokenVerifier(
    IOptionsMonitor<OAuthOptions> options,
    IJwksProvider jwksProvider,
    ILogger<OAuthIdTokenVerifier> logger) : IOAuthIdTokenVerifier, ISingletonDependency
{
    private static readonly string[] GoogleIssuers = ["https://accounts.google.com", "accounts.google.com"];
    private static readonly string[] AppleIssuers = ["https://appleid.apple.com"];

    public Task<OAuthVerifiedIdentity?> VerifyGoogleIdTokenAsync(string idToken, CancellationToken cancellationToken = default)
    {
        var opts = options.CurrentValue;
        return VerifyTokenAsync(
            provider: "google",
            idToken: idToken,
            jwksUrl: string.IsNullOrWhiteSpace(opts.GoogleJwksUrl) ? "https://www.googleapis.com/oauth2/v3/certs" : opts.GoogleJwksUrl,
            expectedIssuers: GoogleIssuers,
            allowedClientIds: opts.GoogleClientIds,
            cancellationToken: cancellationToken);
    }

    public Task<OAuthVerifiedIdentity?> VerifyAppleIdTokenAsync(string idToken, CancellationToken cancellationToken = default)
    {
        var opts = options.CurrentValue;
        return VerifyTokenAsync(
            provider: "apple",
            idToken: idToken,
            jwksUrl: string.IsNullOrWhiteSpace(opts.AppleJwksUrl) ? "https://appleid.apple.com/auth/keys" : opts.AppleJwksUrl,
            expectedIssuers: AppleIssuers,
            allowedClientIds: opts.AppleClientIds,
            cancellationToken: cancellationToken);
    }

    private async Task<OAuthVerifiedIdentity?> VerifyTokenAsync(
        string provider,
        string idToken,
        string jwksUrl,
        string[] expectedIssuers,
        List<string> allowedClientIds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idToken))
        {
            return null;
        }

        if (allowedClientIds == null || allowedClientIds.Count == 0)
        {
            logger.LogWarning("OAuth {Provider} verification rejected because no client IDs are configured in {Section}",
                provider, OAuthOptions.SectionName);
            return null;
        }

        var parts = idToken.Split('.');
        if (parts.Length != 3 || parts.Any(string.IsNullOrWhiteSpace))
        {
            return null;
        }

        JsonDocument headerDoc;
        JsonDocument payloadDoc;
        byte[] signatureBytes;
        try
        {
            headerDoc = JsonDocument.Parse(Base64UrlDecode(parts[0]));
            payloadDoc = JsonDocument.Parse(Base64UrlDecode(parts[1]));
            signatureBytes = Base64UrlDecode(parts[2]);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Malformed {Provider} ID token encoding", provider);
            return null;
        }

        using (headerDoc)
        using (payloadDoc)
        {
            var header = headerDoc.RootElement;
            var payload = payloadDoc.RootElement;

            var alg = GetString(header, "alg");
            if (alg is not ("RS256" or "RS384" or "RS512" or "ES256"))
            {
                logger.LogWarning("Unsupported or insecure JWT alg '{Alg}' for {Provider}", alg, provider);
                return null;
            }

            var kid = GetString(header, "kid");

            // Validate issuer
            var iss = GetString(payload, "iss");
            if (iss == null || !expectedIssuers.Contains(iss, StringComparer.Ordinal))
            {
                logger.LogWarning("Invalid JWT issuer '{Issuer}' for {Provider}", iss, provider);
                return null;
            }

            // Validate audience (string or array of strings)
            if (!AudienceMatches(payload, allowedClientIds))
            {
                logger.LogWarning("JWT audience mismatch for {Provider}", provider);
                return null;
            }

            // Validate exp / nbf
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var skew = Math.Max(0, options.CurrentValue.ClockSkewSeconds);
            if (!TryGetInt64(payload, "exp", out var exp) || exp + skew < now)
            {
                logger.LogDebug("Expired {Provider} ID token", provider);
                return null;
            }

            if (TryGetInt64(payload, "nbf", out var nbf) && nbf - skew > now)
            {
                logger.LogDebug("Not-yet-valid {Provider} ID token", provider);
                return null;
            }

            var email = GetString(payload, "email");
            var sub = GetString(payload, "sub");
            var emailVerified = GetBoolClaim(payload, "email_verified");

            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(sub) || !emailVerified)
            {
                logger.LogDebug("Missing or unverified email claim in {Provider} ID token", provider);
                return null;
            }

            // Verify cryptographic signature against provider JWKS (with one forced refresh on kid miss).
            var signedData = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
            var verified = await VerifySignatureWithJwksAsync(jwksUrl, alg, kid, signedData, signatureBytes, forceRefresh: false, cancellationToken);
            if (!verified)
            {
                verified = await VerifySignatureWithJwksAsync(jwksUrl, alg, kid, signedData, signatureBytes, forceRefresh: true, cancellationToken);
            }

            if (!verified)
            {
                logger.LogWarning("JWT signature verification failed for {Provider} (kid={Kid})", provider, kid);
                return null;
            }

            return new OAuthVerifiedIdentity(provider, sub, email.Trim().ToLowerInvariant(), emailVerified);
        }
    }

    private async Task<bool> VerifySignatureWithJwksAsync(
        string jwksUrl,
        string alg,
        string? kid,
        byte[] signedData,
        byte[] signatureBytes,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        string jwksJson;
        try
        {
            jwksJson = await jwksProvider.GetJwksJsonAsync(jwksUrl, forceRefresh, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to fetch JWKS from {JwksUrl}", jwksUrl);
            return false;
        }

        using var jwksDoc = JsonDocument.Parse(jwksJson);
        if (!jwksDoc.RootElement.TryGetProperty("keys", out var keysElement) || keysElement.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var jwk in keysElement.EnumerateArray())
        {
            var jwkKid = GetString(jwk, "kid");
            if (!string.IsNullOrEmpty(kid) && !string.Equals(kid, jwkKid, StringComparison.Ordinal))
            {
                continue;
            }

            var kty = GetString(jwk, "kty");
            if (alg.StartsWith("RS", StringComparison.Ordinal) && string.Equals(kty, "RSA", StringComparison.Ordinal))
            {
                if (VerifyRsaJwk(jwk, alg, signedData, signatureBytes))
                {
                    return true;
                }
            }
            else if (alg == "ES256" && string.Equals(kty, "EC", StringComparison.Ordinal))
            {
                if (VerifyEcJwk(jwk, signedData, signatureBytes))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool VerifyRsaJwk(JsonElement jwk, string alg, byte[] signedData, byte[] signatureBytes)
    {
        var nStr = GetString(jwk, "n");
        var eStr = GetString(jwk, "e");
        if (string.IsNullOrEmpty(nStr) || string.IsNullOrEmpty(eStr))
        {
            return false;
        }

        var hashAlg = alg switch
        {
            "RS256" => HashAlgorithmName.SHA256,
            "RS384" => HashAlgorithmName.SHA384,
            "RS512" => HashAlgorithmName.SHA512,
            _ => default
        };

        try
        {
            using var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters
            {
                Modulus = Base64UrlDecode(nStr),
                Exponent = Base64UrlDecode(eStr)
            });
            return rsa.VerifyData(signedData, signatureBytes, hashAlg, RSASignaturePadding.Pkcs1);
        }
        catch
        {
            return false;
        }
    }

    private static bool VerifyEcJwk(JsonElement jwk, byte[] signedData, byte[] signatureBytes)
    {
        var crv = GetString(jwk, "crv");
        var xStr = GetString(jwk, "x");
        var yStr = GetString(jwk, "y");
        if (crv != "P-256" || string.IsNullOrEmpty(xStr) || string.IsNullOrEmpty(yStr))
        {
            return false;
        }

        try
        {
            using var ecdsa = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = Base64UrlDecode(xStr), Y = Base64UrlDecode(yStr) }
            });
            return ecdsa.VerifyData(signedData, signatureBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch
        {
            return false;
        }
    }

    private static bool AudienceMatches(JsonElement payload, List<string> allowedClientIds)
    {
        if (!payload.TryGetProperty("aud", out var audElement))
        {
            return false;
        }

        if (audElement.ValueKind == JsonValueKind.String)
        {
            var aud = audElement.GetString();
            return aud != null && allowedClientIds.Contains(aud, StringComparer.Ordinal);
        }

        if (audElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in audElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String &&
                    allowedClientIds.Contains(item.GetString()!, StringComparer.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string? GetString(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    private static bool TryGetInt64(JsonElement element, string property, out long value)
    {
        value = 0;
        if (!element.TryGetProperty(property, out var prop))
        {
            return false;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out value))
        {
            return true;
        }

        return false;
    }

    private static bool GetBoolClaim(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var prop))
        {
            return false;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String => string.Equals(prop.GetString(), "true", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    public static byte[] Base64UrlDecode(string input)
    {
        var s = input.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 0: break;
            case 2: s += "=="; break;
            case 3: s += "="; break;
            default: throw new FormatException("Invalid base64url string");
        }

        return Convert.FromBase64String(s);
    }
}
