using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyTelegram.Messenger.QueryServer.Services;

/// <summary>
/// Web Push encryption (RFC 8291 / RFC 8188 "aes128gcm") and VAPID signing (RFC 8292).
/// All keys are base64url-encoded, per the Web Push API.
/// </summary>
public static class WebPushCrypto
{
    private const int KeyIdLength = 65; // uncompressed P-256 public key (0x04 || X || Y)
    private const int SaltLength = 16;
    private const int TagSize = 16;     // AES-GCM authentication tag length
    private const int DefaultRecordSize = 4096;

    private static readonly byte[] WebPushInfoPrefix = Encoding.ASCII.GetBytes("WebPush: info\0");
    private static readonly byte[] CekInfo = Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0");
    private static readonly byte[] NonceInfo = Encoding.ASCII.GetBytes("Content-Encoding: nonce\0");

    /// <summary>
    /// Encrypts <paramref name="plaintext"/> for a subscriber using their p256dh/auth secrets,
    /// producing the complete aes128gcm HTTP body (RFC 8291 §3.4 / RFC 8188).
    /// </summary>
    public static byte[] Encrypt(string p256DhB64, string authB64, byte[] plaintext)
    {
        var userPublicKey = Base64UrlDecode(p256DhB64);
        var userAuthSecret = Base64UrlDecode(authB64);

        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var salt = new byte[SaltLength];
        RandomNumberGenerator.Fill(salt);

        return EncryptCore(userPublicKey, userAuthSecret, plaintext, ecdh, salt);
    }

    /// <summary>
    /// Deterministic RFC 8291 §3.4 encryption overload using caller-supplied ephemeral private key
    /// (32-byte big-endian P-256 scalar) and 16-byte salt. Useful for verifying RFC 8291 Appendix A vectors.
    /// </summary>
    internal static byte[] EncryptDeterministic(
        byte[] userPublicKey,
        byte[] userAuthSecret,
        byte[] plaintext,
        byte[] ephemeralPrivateKeyD,
        byte[] salt)
    {
        if (salt.Length != SaltLength)
        {
            throw new ArgumentException($"Salt must be {SaltLength} bytes.", nameof(salt));
        }

        if (ephemeralPrivateKeyD.Length != 32)
        {
            throw new ArgumentException("Ephemeral P-256 private scalar must be 32 bytes.", nameof(ephemeralPrivateKeyD));
        }

        using var ecdh = ECDiffieHellman.Create();
        ecdh.ImportParameters(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = ephemeralPrivateKeyD
        });

        return EncryptCore(userPublicKey, userAuthSecret, plaintext, ecdh, salt);
    }

    /// <summary>
    /// Standard RFC 8291 §3.4 / RFC 8188 decryptor for single-record aes128gcm Web Push payloads.
    /// </summary>
    public static byte[] Decrypt(byte[] userPrivateKeyD, byte[] userAuthSecret, ReadOnlySpan<byte> encrypted)
    {
        const int minHeader = SaltLength + 4 + 1;
        if (encrypted.Length < minHeader + KeyIdLength + TagSize + 1)
        {
            throw new CryptographicException("Encrypted Web Push payload is too short.");
        }

        var salt = encrypted[..SaltLength].ToArray();
        var recordSize = BinaryPrimitives.ReadUInt32BigEndian(encrypted.Slice(SaltLength, 4));
        var idLen = encrypted[SaltLength + 4];
        if (idLen != KeyIdLength)
        {
            throw new CryptographicException($"Unexpected keyid length {idLen} (expected {KeyIdLength}).");
        }

        var asPublic = encrypted.Slice(minHeader, idLen).ToArray();
        var body = encrypted[(minHeader + idLen)..];
        if (body.Length < TagSize + 1 || body.Length > recordSize)
        {
            throw new CryptographicException("Invalid aes128gcm record length.");
        }

        using var uaEcdh = ECDiffieHellman.Create();
        uaEcdh.ImportParameters(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = userPrivateKeyD
        });
        var uaPublic = UncompressedPoint(uaEcdh.ExportParameters(includePrivateParameters: false));

        using var asEcdh = ImportUncompressedPublicKey(asPublic);
        var sharedSecret = uaEcdh.DeriveRawSecretAgreement(asEcdh.PublicKey);

        DeriveContentKeys(sharedSecret, userAuthSecret, uaPublic, asPublic, salt, out var cek, out var nonce);

        var cipherLen = body.Length - TagSize;
        var ciphertext = body[..cipherLen];
        var tag = body[cipherLen..];
        var paddedPlaintext = new byte[cipherLen];

        using var aesGcm = new AesGcm(cek, TagSize);
        aesGcm.Decrypt(nonce, ciphertext, tag, paddedPlaintext);

        // RFC 8188 §2: strip trailing 0x00 padding bytes and expect final record delimiter 0x02.
        var end = paddedPlaintext.Length - 1;
        while (end >= 0 && paddedPlaintext[end] == 0x00)
        {
            end--;
        }

        if (end < 0 || paddedPlaintext[end] != 0x02)
        {
            throw new CryptographicException("Missing RFC 8188 final record delimiter (0x02).");
        }

        return paddedPlaintext[..end];
    }

    private static byte[] EncryptCore(
        byte[] userPublicKey,
        byte[] userAuthSecret,
        byte[] plaintext,
        ECDiffieHellman asEcdh,
        byte[] salt)
    {
        if (userPublicKey.Length != KeyIdLength || userPublicKey[0] != 0x04)
        {
            throw new ArgumentException("Subscriber p256dh key must be a 65-byte uncompressed P-256 point.", nameof(userPublicKey));
        }

        var ephemeralPublicUncompressed = UncompressedPoint(asEcdh.ExportParameters(includePrivateParameters: false));
        using var userEcdh = ImportUncompressedPublicKey(userPublicKey);

        // RFC 8291 §3.3: raw ECDH shared secret (X-coordinate, 32 bytes), NOT SHA-256 hashed.
        var sharedSecret = asEcdh.DeriveRawSecretAgreement(userEcdh.PublicKey);

        // RFC 8291 §3.4:
        //   PRK_key = HKDF-Extract(salt=auth_secret, IKM=ecdh_secret)
        //   key_info = "WebPush: info\0" || ua_public || as_public
        //   IKM = HKDF-Expand(PRK_key, key_info, 32)
        //   PRK = HKDF-Extract(salt=salt, IKM=IKM)
        //   CEK = HKDF-Expand(PRK, "Content-Encoding: aes128gcm\0", 16)
        //   NONCE = HKDF-Expand(PRK, "Content-Encoding: nonce\0", 12)
        DeriveContentKeys(sharedSecret, userAuthSecret, userPublicKey, ephemeralPublicUncompressed, salt, out var cek, out var nonce);

        // Single record: plaintext || delimiter 0x02.
        var record = new byte[plaintext.Length + 1];
        Buffer.BlockCopy(plaintext, 0, record, 0, plaintext.Length);
        record[plaintext.Length] = 0x02;

        // Ensure record size (rs) in header is strictly large enough for record + tag (RFC 8188 §2.1).
        var recordSize = (uint)Math.Max(DefaultRecordSize, record.Length + TagSize + 1);

        using var aesGcm = new AesGcm(cek, TagSize);
        var ciphertext = new byte[record.Length];
        var tag = new byte[TagSize];
        aesGcm.Encrypt(nonce, record, ciphertext, tag);

        // Header: salt(16) || rs(4 big-endian) || idlen(1) || keyid(65-byte ephemeral public key)
        var header = new byte[SaltLength + 4 + 1 + KeyIdLength];
        Buffer.BlockCopy(salt, 0, header, 0, SaltLength);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(SaltLength), recordSize);
        header[SaltLength + 4] = (byte)KeyIdLength;
        Buffer.BlockCopy(ephemeralPublicUncompressed, 0, header, SaltLength + 5, KeyIdLength);

        return Concat(header, ciphertext, tag);
    }

    private static void DeriveContentKeys(
        byte[] sharedSecret,
        byte[] userAuthSecret,
        byte[] uaPublic,
        byte[] asPublic,
        byte[] salt,
        out byte[] cek,
        out byte[] nonce)
    {
        var prkKey = HkdfExtract(userAuthSecret, sharedSecret);
        var keyInfo = Concat(WebPushInfoPrefix, uaPublic, asPublic);
        var ikm = HkdfExpand(prkKey, keyInfo, 32);

        var prk = HkdfExtract(salt, ikm);
        cek = HkdfExpand(prk, CekInfo, 16);
        nonce = HkdfExpand(prk, NonceInfo, 12);
    }

    private static ECDiffieHellman ImportUncompressedPublicKey(byte[] uncompressedPoint)
    {
        if (uncompressedPoint.Length != KeyIdLength || uncompressedPoint[0] != 0x04)
        {
            throw new CryptographicException("Invalid uncompressed P-256 public key.");
        }

        var ecdh = ECDiffieHellman.Create();
        ecdh.ImportParameters(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = uncompressedPoint[1..33].ToArray(),
                Y = uncompressedPoint[33..65].ToArray()
            }
        });
        return ecdh;
    }

    /// <summary>Builds the VAPID ES256 JWT (Authorization: vapid t=...).</summary>
    public static string BuildVapidJwt(string privateKeyB64, string publicKeyB64, string subject, string endpoint)
    {
        var header = JsonSerializer.Serialize(new { typ = "JWT", alg = "ES256" });
        var origin = new Uri(endpoint).GetLeftPart(UriPartial.Authority);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload = JsonSerializer.Serialize(new
        {
            aud = origin,
            exp = now + 12 * 3600,
            sub = subject
        });

        var headerB64 = PushPayloadEncryptor.Base64UrlEncode(Encoding.UTF8.GetBytes(header));
        var payloadB64 = PushPayloadEncryptor.Base64UrlEncode(Encoding.UTF8.GetBytes(payload));
        var signingInput = Encoding.UTF8.GetBytes($"{headerB64}.{payloadB64}");

        using var ecdsa = ImportVapidPrivateKey(privateKeyB64);
        var joseSig = ecdsa.SignData(signingInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var sigB64 = PushPayloadEncryptor.Base64UrlEncode(joseSig);

        return $"{headerB64}.{payloadB64}.{sigB64}";
    }

    /// <summary>Returns the uncompressed P-256 public key (base64url) for the given private key.</summary>
    public static string PublicKeyFromPrivate(string privateKeyB64)
    {
        using var ecdsa = ImportVapidPrivateKey(privateKeyB64);
        var pub = ecdsa.ExportParameters(includePrivateParameters: false);
        return PushPayloadEncryptor.Base64UrlEncode(UncompressedPoint(pub));
    }

    private static ECDsa ImportVapidPrivateKey(string privateKeyB64)
    {
        var ecdsa = ECDsa.Create();
        var trimmed = privateKeyB64.Trim();
        if (trimmed.Contains("BEGIN", StringComparison.Ordinal))
        {
            ecdsa.ImportFromPem(trimmed.Replace("\\n", "\n"));
            return ecdsa;
        }

        var raw = Base64UrlDecode(trimmed);
        if (raw.Length == 32)
        {
            ecdsa.ImportParameters(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                D = raw
            });
            return ecdsa;
        }

        try
        {
            ecdsa.ImportECPrivateKey(raw, out _);
            return ecdsa;
        }
        catch (CryptographicException)
        {
            ecdsa.ImportPkcs8PrivateKey(raw, out _);
            return ecdsa;
        }
    }

    internal static byte[] UncompressedPoint(ECParameters p)
    {
        var bytes = new byte[KeyIdLength];
        bytes[0] = 0x04;
        var x = p.Q.X!;
        var y = p.Q.Y!;
        Buffer.BlockCopy(x, 0, bytes, 1 + (32 - x.Length), x.Length);
        Buffer.BlockCopy(y, 0, bytes, 33 + (32 - y.Length), y.Length);
        return bytes;
    }

    // --- HKDF (RFC 5869) ---
    private static byte[] HkdfExtract(byte[] salt, byte[] ikm)
    {
        using var hmac = new HMACSHA256(salt);
        return hmac.ComputeHash(ikm);
    }

    private static byte[] HkdfExpand(byte[] prk, byte[] info, int length)
    {
        using var hmac = new HMACSHA256(prk);
        var t = Array.Empty<byte>();
        var okm = new byte[length];
        var okmOffset = 0;
        var counter = 1;
        while (okmOffset < length)
        {
            var input = Concat(t, info, new[] { (byte)counter });
            t = hmac.ComputeHash(input);
            var toCopy = Math.Min(t.Length, length - okmOffset);
            Buffer.BlockCopy(t, 0, okm, okmOffset, toCopy);
            okmOffset += toCopy;
            counter++;
        }
        return okm;
    }

    private static byte[] Concat(params byte[][] arrays)
    {
        var total = arrays.Sum(a => a.Length);
        var result = new byte[total];
        var offset = 0;
        foreach (var array in arrays)
        {
            Buffer.BlockCopy(array, 0, result, offset, array.Length);
            offset += array.Length;
        }
        return result;
    }

    internal static byte[] Base64UrlDecode(string s)
    {
        var padded = s.Replace('-', '+').Replace('_', '/');
        padded = (padded.Length % 4) switch
        {
            2 => padded + "==",
            3 => padded + "=",
            _ => padded
        };
        return Convert.FromBase64String(padded);
    }
}
