using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace MyTelegram.MyPortal.Services;

/// <summary>
/// Encrypts sensitive push credentials (FCM service account JSON, WNS client secret) at rest in
/// MongoDB using AES-256-GCM.
/// </summary>
public sealed class SecretProtector
{
    private readonly byte[] _key;

    public SecretProtector(IOptions<PortalOptions> options, ILogger<SecretProtector> logger)
    {
        var raw = options.Value.EncryptionKeyBase64?.Trim();
        if (!string.IsNullOrEmpty(raw))
        {
            try
            {
                var decoded = Convert.FromBase64String(raw);
                _key = decoded.Length == 32 ? decoded : SHA256.HashData(decoded);
            }
            catch (FormatException)
            {
                _key = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
            }
        }
        else
        {
            logger.LogWarning("Portal:EncryptionKeyBase64 is not configured; using ephemeral key (credentials will not decrypt across restarts)");
            _key = RandomNumberGenerator.GetBytes(32);
        }
    }

    public string Encrypt(string plaintext)
    {
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plainBytes.Length];
        var tag = new byte[16];

        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(nonce, plainBytes, cipher, tag);

        var packed = new byte[1 + nonce.Length + tag.Length + cipher.Length];
        packed[0] = 1; // format version
        nonce.CopyTo(packed, 1);
        tag.CopyTo(packed, 1 + nonce.Length);
        cipher.CopyTo(packed, 1 + nonce.Length + tag.Length);
        return Convert.ToBase64String(packed);
    }

    public string Decrypt(string ciphertextBase64)
    {
        var packed = Convert.FromBase64String(ciphertextBase64);
        if (packed.Length < 1 + 12 + 16 || packed[0] != 1)
        {
            throw new CryptographicException("Unsupported encrypted payload format");
        }

        var nonce = packed.AsSpan(1, 12);
        var tag = packed.AsSpan(13, 16);
        var cipher = packed.AsSpan(29);
        var plain = new byte[cipher.Length];

        using var aes = new AesGcm(_key, 16);
        aes.Decrypt(nonce, cipher, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }
}
