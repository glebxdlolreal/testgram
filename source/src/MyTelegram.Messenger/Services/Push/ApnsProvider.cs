using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace MyTelegram.Messenger.Services.Push;

public static class ApnsProvider
{
    private static readonly ConcurrentDictionary<string, (string Token, DateTime ExpiresAt)> CachedProviderJwts = new();
    private static readonly SemaphoreSlim JwtGate = new(1, 1);

    /// <summary>Provider JWT valid up to 1h; cache and refresh ~5min before expiry.</summary>
    public static async Task<string> GetProviderJwtAsync(PushConfig.ApnsConfig cfg)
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

        var headerB64 = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(header));
        var payloadB64 = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payload));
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
        var sigB64 = Base64Url.EncodeToString(joseSig);
        return $"{headerB64}.{payloadB64}.{sigB64}";
    }
}
