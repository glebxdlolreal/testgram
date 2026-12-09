using System.Security.Cryptography;
using System.Text;

namespace MyTelegram.ApiApps;

/// <summary>
/// Shared AES-256-GCM encryption/decryption and key derivation for per-app push credentials
/// stored in MongoDB <c>api_apps</c> (<c>FcmCredentials</c> / <c>WnsCredentials</c>).
/// Used by both <c>MyTelegram.MyPortal</c> (encryption on save) and <c>MyTelegram.Messenger.QueryServer</c>
/// (decryption on push dispatch) so both processes derive the identical key.
/// </summary>
public static class ApiAppSecretCrypto
{
    private const byte FormatVersion = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const string FallbackKeyDomain = "mytelegram:portal-secret:v1:";

    public static byte[] DeriveKey(
        string? encryptionKeyBase64,
        string? accessHashSecretKey,
        out bool usedFallback,
        out bool usedEphemeral)
    {
        var raw = encryptionKeyBase64?.Trim();
        if (!string.IsNullOrEmpty(raw))
        {
            usedFallback = false;
            usedEphemeral = false;
            try
            {
                var decoded = Convert.FromBase64String(raw);
                return decoded.Length == 32 ? decoded : SHA256.HashData(decoded);
            }
            catch (FormatException)
            {
                return SHA256.HashData(Encoding.UTF8.GetBytes(raw));
            }
        }

        var accessHashKey = accessHashSecretKey?.Trim();
        if (!string.IsNullOrEmpty(accessHashKey))
        {
            usedFallback = true;
            usedEphemeral = false;
            return SHA256.HashData(Encoding.UTF8.GetBytes(FallbackKeyDomain + accessHashKey));
        }

        usedFallback = false;
        usedEphemeral = true;
        return RandomNumberGenerator.GetBytes(32);
    }

    public static string Encrypt(byte[] key, string plaintext)
    {
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plainBytes.Length];
        var tag = new byte[TagSize];

        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plainBytes, cipher, tag);

        var packed = new byte[1 + NonceSize + TagSize + cipher.Length];
        packed[0] = FormatVersion;
        nonce.CopyTo(packed, 1);
        tag.CopyTo(packed, 1 + NonceSize);
        cipher.CopyTo(packed, 1 + NonceSize + TagSize);
        return Convert.ToBase64String(packed);
    }

    public static string Decrypt(byte[] key, string ciphertextBase64)
    {
        var packed = Convert.FromBase64String(ciphertextBase64);
        if (packed.Length < 1 + NonceSize + TagSize || packed[0] != FormatVersion)
        {
            throw new CryptographicException("Unsupported encrypted payload format");
        }

        var nonce = packed.AsSpan(1, NonceSize);
        var tag = packed.AsSpan(1 + NonceSize, TagSize);
        var cipher = packed.AsSpan(1 + NonceSize + TagSize);
        var plain = new byte[cipher.Length];

        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(nonce, cipher, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }
}
