using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.VideoProcessing;
using MyTelegram.Schema;
using MyTelegram.Schema.Upload;

namespace MyTelegram.Messenger.Services.Upload;

public sealed record CdnFileTokenPayload(
    long FileId,
    string? ThumbSizeType,
    byte[] EncryptionKey,
    byte[] EncryptionIv,
    long ExpiresAtUnix);

/// <summary>
/// Self-hosted CDN file service backed by <see cref="IStoredFileStorage"/> and RSA public keys.
/// Implements the Telegram CDN protocol (<c>help.getCdnConfig</c>, <c>upload.getCdnFile</c>,
/// <c>upload.getCdnFileHashes</c>, <c>upload.reuploadCdnFile</c>) with AES-256-CTR transport encryption
/// and 128 KB SHA-256 verification hashes.
/// </summary>
public interface ICdnFileService
{
    bool IsEnabled { get; }

    TCdnConfig GetCdnConfig();

    byte[] CreateFileToken(
        long fileId,
        byte[] encryptionKey,
        byte[] encryptionIv,
        string? thumbSizeType = null,
        TimeSpan? ttl = null);

    bool TryDecodeFileToken(ReadOnlySpan<byte> token, out CdnFileTokenPayload? payload);

    Task<ICdnFile> GetCdnFileAsync(ReadOnlyMemory<byte> fileToken, long offset, int limit, CancellationToken cancellationToken = default);

    Task<TVector<IFileHash>> GetCdnFileHashesAsync(ReadOnlyMemory<byte> fileToken, long offset, CancellationToken cancellationToken = default);

    Task<TVector<IFileHash>> ReuploadCdnFileAsync(ReadOnlyMemory<byte> fileToken, ReadOnlyMemory<byte> requestToken, CancellationToken cancellationToken = default);

    Task<TVector<IFileHash>> ComputeFileHashesAsync(
        long fileId,
        long offset,
        long? uploaderUserId = null,
        string? thumbSizeType = null,
        CancellationToken cancellationToken = default);
}

public sealed class CdnFileService : ICdnFileService, ISingletonDependency
{
    public const int HashChunkSize = 128 * 1024;
    public const int MaxChunkLimit = 1024 * 1024;
    private const byte TokenVersion = 1;
    private const int MacLength = 32;
    private const string TokenCollectionName = "cdn_file_tokens";

    private readonly IMongoDatabase _mongoDatabase;
    private readonly IStoredFileStorage _storedFileStorage;
    private readonly IOptionsMonitor<MyTelegramMessengerServerOptions> _options;
    private readonly IConfiguration _configuration;
    private readonly ILogger<CdnFileService> _logger;
    private readonly object _keyLock = new();
    private string? _generatedPublicKeyPem;

    public CdnFileService(
        IMongoDatabase mongoDatabase,
        IStoredFileStorage storedFileStorage,
        IOptionsMonitor<MyTelegramMessengerServerOptions> options,
        IConfiguration configuration,
        ILogger<CdnFileService> logger)
    {
        _mongoDatabase = mongoDatabase;
        _storedFileStorage = storedFileStorage;
        _options = options;
        _configuration = configuration;
        _logger = logger;
    }

    public bool IsEnabled => _options.CurrentValue.Cdn?.Enabled == true;

    public TCdnConfig GetCdnConfig()
    {
        var cdn = _options.CurrentValue.Cdn;
        if (cdn is not { Enabled: true })
        {
            return new TCdnConfig { PublicKeys = new TVector<ICdnPublicKey>() };
        }

        var publicKeyPem = ResolvePublicKeyPem(cdn);
        if (string.IsNullOrWhiteSpace(publicKeyPem))
        {
            return new TCdnConfig { PublicKeys = new TVector<ICdnPublicKey>() };
        }

        return new TCdnConfig
        {
            PublicKeys = new TVector<ICdnPublicKey>
            {
                new TCdnPublicKey
                {
                    DcId = cdn.DcId > 0 ? cdn.DcId : 203,
                    PublicKey = publicKeyPem
                }
            }
        };
    }

    public byte[] CreateFileToken(
        long fileId,
        byte[] encryptionKey,
        byte[] encryptionIv,
        string? thumbSizeType = null,
        TimeSpan? ttl = null)
    {
        if (encryptionKey.Length != 32)
        {
            throw new ArgumentException("CDN encryption key must be 32 bytes (AES-256).", nameof(encryptionKey));
        }

        if (encryptionIv.Length != 16)
        {
            throw new ArgumentException("CDN encryption IV must be 16 bytes.", nameof(encryptionIv));
        }

        var ttlSeconds = (int)(ttl?.TotalSeconds ?? Math.Max(60, _options.CurrentValue.Cdn?.TokenTtlSeconds ?? 3600));
        var expiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + ttlSeconds;
        var thumbBytes = string.IsNullOrEmpty(thumbSizeType) ? [] : Encoding.UTF8.GetBytes(thumbSizeType);

        // Layout: [version:1][fileId:8][expiresAt:8][key:32][iv:16][thumbLen:1][thumbBytes:N][hmacSha256:32]
        var payloadLen = 1 + 8 + 8 + 32 + 16 + 1 + thumbBytes.Length;
        var token = new byte[payloadLen + MacLength];
        var span = token.AsSpan();
        span[0] = TokenVersion;
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(1, 8), fileId);
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(9, 8), expiresAt);
        encryptionKey.CopyTo(span.Slice(17, 32));
        encryptionIv.CopyTo(span.Slice(49, 16));
        span[65] = (byte)thumbBytes.Length;
        if (thumbBytes.Length > 0)
        {
            thumbBytes.CopyTo(span.Slice(66, thumbBytes.Length));
        }

        var mac = HMACSHA256.HashData(GetSigningKey(), span[..payloadLen]);
        mac.CopyTo(span.Slice(payloadLen, MacLength));
        return token;
    }

    public bool TryDecodeFileToken(ReadOnlySpan<byte> token, out CdnFileTokenPayload? payload)
    {
        payload = null;
        if (token.Length < 66 + MacLength || token[0] != TokenVersion)
        {
            return false;
        }

        var thumbLen = token[65];
        var payloadLen = 66 + thumbLen;
        if (token.Length != payloadLen + MacLength)
        {
            return false;
        }

        var expectedMac = HMACSHA256.HashData(GetSigningKey(), token[..payloadLen]);
        var actualMac = token.Slice(payloadLen, MacLength);
        if (!CryptographicOperations.FixedTimeEquals(expectedMac, actualMac))
        {
            return false;
        }

        var fileId = BinaryPrimitives.ReadInt64LittleEndian(token.Slice(1, 8));
        var expiresAt = BinaryPrimitives.ReadInt64LittleEndian(token.Slice(9, 8));
        var key = token.Slice(17, 32).ToArray();
        var iv = token.Slice(49, 16).ToArray();
        var thumb = thumbLen > 0 ? Encoding.UTF8.GetString(token.Slice(66, thumbLen)) : null;
        payload = new CdnFileTokenPayload(fileId, thumb, key, iv, expiresAt);
        return true;
    }

    public async Task<ICdnFile> GetCdnFileAsync(
        ReadOnlyMemory<byte> fileToken,
        long offset,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (offset < 0)
        {
            RpcErrors.RpcErrors400.OffsetInvalid.ThrowRpcError();
        }

        if (limit <= 0 || limit > MaxChunkLimit)
        {
            RpcErrors.RpcErrors400.LimitInvalid.ThrowRpcError();
        }

        if (!IsEnabled)
        {
            return new TCdnFileReuploadNeeded { RequestToken = fileToken.ToArray() };
        }

        if (!TryDecodeFileToken(fileToken.Span, out var payload) || payload == null)
        {
            return new TCdnFileReuploadNeeded { RequestToken = fileToken.ToArray() };
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (payload.ExpiresAtUnix < now)
        {
            return new TCdnFileReuploadNeeded { RequestToken = fileToken.ToArray() };
        }

        var fileBytes = await ReadFileBytesAsync(payload.FileId, uploaderUserId: null, payload.ThumbSizeType, cancellationToken);
        if (fileBytes == null)
        {
            return new TCdnFileReuploadNeeded { RequestToken = fileToken.ToArray() };
        }

        if (offset >= fileBytes.Length)
        {
            return new TCdnFile { Bytes = ReadOnlyMemory<byte>.Empty };
        }

        var sliceLen = (int)Math.Min(limit, fileBytes.Length - offset);
        var slice = new byte[sliceLen];
        Buffer.BlockCopy(fileBytes, (int)offset, slice, 0, sliceLen);

        // Encrypt CDN chunk using AES-256-CTR starting at block index (offset / 16) per https://corefork.telegram.org/cdn
        var encrypted = EncryptAesCtrAtOffset(slice, payload.EncryptionKey, payload.EncryptionIv, offset);
        return new TCdnFile { Bytes = encrypted };
    }

    public async Task<TVector<IFileHash>> GetCdnFileHashesAsync(
        ReadOnlyMemory<byte> fileToken,
        long offset,
        CancellationToken cancellationToken = default)
    {
        if (offset < 0)
        {
            RpcErrors.RpcErrors400.OffsetInvalid.ThrowRpcError();
        }

        if (!IsEnabled || !TryDecodeFileToken(fileToken.Span, out var payload) || payload == null)
        {
            return new TVector<IFileHash>();
        }

        return await ComputeFileHashesAsync(
            payload.FileId,
            offset,
            uploaderUserId: null,
            payload.ThumbSizeType,
            cancellationToken);
    }

    public async Task<TVector<IFileHash>> ReuploadCdnFileAsync(
        ReadOnlyMemory<byte> fileToken,
        ReadOnlyMemory<byte> requestToken,
        CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            return new TVector<IFileHash>();
        }

        CdnFileTokenPayload? payload = null;
        if (!TryDecodeFileToken(fileToken.Span, out payload) &&
            !TryDecodeFileToken(requestToken.Span, out payload))
        {
            return new TVector<IFileHash>();
        }

        if (payload == null)
        {
            return new TVector<IFileHash>();
        }

        // Record reupload event in cdn_file_tokens so audit/TTL tracking sees the refresh.
        try
        {
            var tokenHash = Convert.ToHexString(SHA256.HashData(fileToken.Span));
            await _mongoDatabase.GetCollection<BsonDocument>(TokenCollectionName).ReplaceOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", tokenHash),
                new BsonDocument
                {
                    ["_id"] = tokenHash,
                    ["FileId"] = payload.FileId,
                    ["ReuploadedAt"] = DateTime.UtcNow
                },
                new ReplaceOptions { IsUpsert = true },
                cancellationToken);
        }
        catch
        {
            // Best-effort tracking.
        }

        return await ComputeFileHashesAsync(
            payload.FileId,
            offset: 0,
            uploaderUserId: null,
            payload.ThumbSizeType,
            cancellationToken);
    }

    public async Task<TVector<IFileHash>> ComputeFileHashesAsync(
        long fileId,
        long offset,
        long? uploaderUserId = null,
        string? thumbSizeType = null,
        CancellationToken cancellationToken = default)
    {
        if (offset < 0)
        {
            RpcErrors.RpcErrors400.OffsetInvalid.ThrowRpcError();
        }

        var hashes = new TVector<IFileHash>();
        var data = await ReadFileBytesAsync(fileId, uploaderUserId, thumbSizeType, cancellationToken);
        if (data == null || offset >= data.Length)
        {
            return hashes;
        }

        var cursor = offset;
        while (cursor < data.Length)
        {
            var chunkLen = (int)Math.Min(HashChunkSize, data.Length - cursor);
            var hash = SHA256.HashData(data.AsSpan((int)cursor, chunkLen));
            hashes.Add(new TFileHash
            {
                Offset = cursor,
                Limit = chunkLen,
                Hash = hash
            });
            cursor += chunkLen;
        }

        return hashes;
    }

    internal static byte[] EncryptAesCtrAtOffset(byte[] input, byte[] key, byte[] iv, long byteOffset)
    {
        var output = new byte[input.Length];
        if (input.Length == 0)
        {
            return output;
        }

        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        aes.Key = key;
        using var encryptor = aes.CreateEncryptor();

        var counter = new byte[16];
        iv.CopyTo(counter, 0);
        var blockOffset = (ulong)(byteOffset / 16);
        var intraBlockOffset = (int)(byteOffset % 16);
        AddToCounterBigEndian(counter, blockOffset);

        var counterBlock = new byte[16];
        var keyStream = new byte[16];
        var inputPos = 0;

        while (inputPos < input.Length)
        {
            counter.CopyTo(counterBlock, 0);
            encryptor.TransformBlock(counterBlock, 0, 16, keyStream, 0);

            var ksStart = intraBlockOffset;
            var count = Math.Min(16 - ksStart, input.Length - inputPos);
            for (var i = 0; i < count; i++)
            {
                output[inputPos + i] = (byte)(input[inputPos + i] ^ keyStream[ksStart + i]);
            }

            inputPos += count;
            intraBlockOffset = 0;
            AddToCounterBigEndian(counter, 1);
        }

        return output;
    }

    private static void AddToCounterBigEndian(byte[] counter, ulong addend)
    {
        if (addend == 0)
        {
            return;
        }

        var carry = addend;
        for (var i = counter.Length - 1; i >= 0 && carry > 0; i--)
        {
            var sum = (ulong)counter[i] + (carry & 0xFF);
            counter[i] = (byte)(sum & 0xFF);
            carry = (carry >> 8) + (sum >> 8);
        }
    }

    private async Task<byte[]?> ReadFileBytesAsync(
        long fileId,
        long? uploaderUserId,
        string? thumbSizeType,
        CancellationToken cancellationToken)
    {
        // 1. Check staged file_parts first when thumbSizeType is null (recently uploaded files).
        if (string.IsNullOrEmpty(thumbSizeType))
        {
            var partsCollection = _mongoDatabase.GetCollection<BsonDocument>("file_parts");
            var filter = uploaderUserId.HasValue
                ? Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Eq("UserId", uploaderUserId.Value),
                    Builders<BsonDocument>.Filter.Eq("FileId", fileId))
                : Builders<BsonDocument>.Filter.Eq("FileId", fileId);

            var parts = await partsCollection.Find(filter)
                .Sort(Builders<BsonDocument>.Sort.Ascending("FilePart"))
                .ToListAsync(cancellationToken);
            if (parts.Count > 0)
            {
                using var ms = new MemoryStream();
                foreach (var part in parts)
                {
                    if (part.TryGetValue("Bytes", out var bytesVal) && bytesVal.IsBsonBinaryData)
                    {
                        var bytes = bytesVal.AsBsonBinaryData.Bytes;
                        ms.Write(bytes, 0, bytes.Length);
                    }
                }

                if (ms.Length > 0)
                {
                    return ms.ToArray();
                }
            }
        }

        // 2. Fallback to stored object in MinIO via IStoredFileStorage (handles AES-CTR decryption transparently).
        var tempPath = Path.Combine(Path.GetTempPath(), $"cdn-read-{fileId}-{Guid.NewGuid():N}.bin");
        try
        {
            var downloaded = await _storedFileStorage.DownloadToFileAsync(fileId, tempPath, thumbSizeType, cancellationToken);
            if (!downloaded || !File.Exists(tempPath))
            {
                return null;
            }

            return await File.ReadAllBytesAsync(tempPath, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to read file {FileId} from IStoredFileStorage", fileId);
            return null;
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignore temp cleanup failure.
            }
        }
    }

    private string ResolvePublicKeyPem(CdnConfig cdn)
    {
        if (!string.IsNullOrWhiteSpace(cdn.PublicKeyPem))
        {
            return cdn.PublicKeyPem.Trim();
        }

        if (!string.IsNullOrWhiteSpace(cdn.PrivateKeyPem))
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(cdn.PrivateKeyPem);
            return rsa.ExportRSAPublicKeyPem();
        }

        lock (_keyLock)
        {
            if (_generatedPublicKeyPem == null)
            {
                using var rsa = RSA.Create(2048);
                _generatedPublicKeyPem = rsa.ExportRSAPublicKeyPem();
                _logger.LogWarning(
                    "App:Cdn:Enabled is true but App:Cdn:PublicKeyPem is empty; generated an ephemeral RSA-2048 key. " +
                    "Configure App__Cdn__PublicKeyPem for stable keys across restarts.");
            }

            return _generatedPublicKeyPem;
        }
    }

    private byte[] GetSigningKey()
    {
        var configured = _options.CurrentValue.Cdn?.SigningKey;
        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = _configuration["App:AccessHashSecretKey"]
                ?? _configuration["App:EncryptionConfig:Key"]
                ?? "testgram-cdn-signing-fallback";
        }

        return SHA256.HashData(Encoding.UTF8.GetBytes($"cdn-token-mac:{configured}"));
    }
}
