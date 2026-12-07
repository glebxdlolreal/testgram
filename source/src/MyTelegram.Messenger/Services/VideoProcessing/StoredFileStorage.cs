using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.VideoProcessing;

/// <summary>
/// Reads and writes the raw file objects the file server keeps in the object store.
/// </summary>
/// <remarks>
/// Files live in the MinIO bucket under their file id, and a body is AES-CTR encrypted whenever the
/// file server recorded a key for it (uploads from clients); server generated files, like the ones
/// created for sticker sets, are stored as-is and carry no key.
/// </remarks>
public interface IStoredFileStorage
{
    /// <summary>
    /// Downloads a stored file into <paramref name="destinationPath"/>, decrypting it when needed.
    /// Returns false when the object does not exist.
    /// </summary>
    Task<bool> DownloadToFileAsync(long fileId, string destinationPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads a stored thumbnail/variant object (<c>{fileId}_{thumbSizeType}</c>) into
    /// <paramref name="destinationPath"/>, decrypting it with <paramref name="fileId"/>'s key when present.
    /// Returns false when the object does not exist.
    /// </summary>
    Task<bool> DownloadToFileAsync(long fileId, string destinationPath, string? thumbSizeType,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores a file body under <paramref name="fileId"/>, without encryption. A
    /// <paramref name="thumbSizeType"/> stores it as that thumbnail of the file instead, which is the
    /// <c>{fileId}_{type}</c> object the file server serves for <c>document.thumbs</c>.
    /// </summary>
    Task UploadFileAsync(long fileId, string sourcePath, CancellationToken cancellationToken = default,
        string? thumbSizeType = null);

    /// <summary>
    /// Encrypts <paramref name="sourcePath"/> with the existing AES-256-CTR key/iv recorded for
    /// <paramref name="fileId"/> in <c>eventflow-filereadmodel</c> and stores it as <c>{fileId}</c> or
    /// <c>{fileId}_{thumbSizeType}</c>, matching the exact format the closed file server decrypts on
    /// <c>upload.getFile</c>.
    /// </summary>
    Task UploadEncryptedFileAsync(long fileId, string sourcePath, CancellationToken cancellationToken = default,
        string? thumbSizeType = null);

    /// <summary>
    /// Deletes a stored object (<c>{fileId}</c> or <c>{fileId}_{thumbSizeType}</c>) from MinIO.
    /// Missing objects (404) are treated as already deleted.
    /// </summary>
    Task DeleteObjectAsync(long fileId, string? thumbSizeType = null, CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public class StoredFileStorage(
    IConfiguration configuration,
    IMongoDatabase mongoDatabase,
    ILogger<StoredFileStorage> logger)
    : IStoredFileStorage, ITransientDependency
{
    private const string Region = "us-east-1";
    private const int BufferSize = 1 << 20;
    private const string EmptyPayloadSha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromMinutes(30) };

    private string Endpoint
    {
        get
        {
            var endpoint = configuration["Minio:Endpoint"] ?? "minio:9000";
            if (!endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                endpoint = $"http://{endpoint}";
            }

            return endpoint.TrimEnd('/');
        }
    }

    private string Bucket => configuration["Minio:BucketName"] ?? "tg-files";
    private string AccessKey => configuration["Minio:AccessKey"] ?? string.Empty;
    private string SecretKey => configuration["Minio:SecretKey"] ?? string.Empty;

    public Task<bool> DownloadToFileAsync(long fileId, string destinationPath,
        CancellationToken cancellationToken = default)
    {
        return DownloadToFileAsync(fileId, destinationPath, thumbSizeType: null, cancellationToken);
    }

    public async Task<bool> DownloadToFileAsync(long fileId, string destinationPath, string? thumbSizeType,
        CancellationToken cancellationToken = default)
    {
        var objectName = BuildObjectName(fileId, thumbSizeType);
        var url = $"{Endpoint}/{Bucket}/{Uri.EscapeDataString(objectName)}";
        using var response = await HttpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("File object {ObjectName} is not in the object store ({StatusCode})", objectName, response.StatusCode);
            return false;
        }

        var (key, iv) = await LoadEncryptionKeyAsync(fileId);

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var destination = File.Create(destinationPath, BufferSize);

        if (key == null || iv == null)
        {
            await source.CopyToAsync(destination, cancellationToken);
            return true;
        }

        await TransformCtrAsync(source, destination, key, iv, cancellationToken);
        return true;
    }

    public Task UploadFileAsync(long fileId, string sourcePath,
        CancellationToken cancellationToken = default, string? thumbSizeType = null)
    {
        return UploadRawFileAsync(BuildObjectName(fileId, thumbSizeType), sourcePath, cancellationToken);
    }

    public async Task UploadEncryptedFileAsync(long fileId, string sourcePath,
        CancellationToken cancellationToken = default, string? thumbSizeType = null)
    {
        var (key, iv) = await LoadEncryptionKeyAsync(fileId);
        if (key == null || iv == null)
        {
            throw new InvalidOperationException(
                $"Encryption key for file {fileId} was not found in eventflow-filereadmodel.");
        }

        var encryptedPath = Path.Combine(Path.GetTempPath(), $"enc-{fileId}-{Guid.NewGuid():N}.bin");
        try
        {
            await using (var source = File.OpenRead(sourcePath))
            await using (var destination = File.Create(encryptedPath, BufferSize))
            {
                await TransformCtrAsync(source, destination, key, iv, cancellationToken);
            }

            await UploadRawFileAsync(BuildObjectName(fileId, thumbSizeType), encryptedPath, cancellationToken);
        }
        finally
        {
            try
            {
                if (File.Exists(encryptedPath))
                {
                    File.Delete(encryptedPath);
                }
            }
            catch
            {
                // Best-effort cleanup of temp encrypted copy.
            }
        }
    }

    public async Task DeleteObjectAsync(long fileId, string? thumbSizeType = null,
        CancellationToken cancellationToken = default)
    {
        var objectName = BuildObjectName(fileId, thumbSizeType);
        try
        {
            using var request = CreateSignedRequest(HttpMethod.Delete, objectName, EmptyPayloadSha256);
            using var response = await HttpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.NotFound)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                logger.LogWarning("Could not delete object {ObjectName} from MinIO: {StatusCode} {Body}",
                    objectName, (int)response.StatusCode, body);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to delete temporary object {ObjectName} from MinIO", objectName);
        }
    }

    private async Task UploadRawFileAsync(string objectName, string sourcePath, CancellationToken cancellationToken)
    {
        var payloadHash = await ComputeSha256Async(sourcePath, cancellationToken);
        using var request = CreateSignedRequest(HttpMethod.Put, objectName, payloadHash);

        await using var stream = File.OpenRead(sourcePath);
        request.Content = new StreamContent(stream, BufferSize);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentLength = stream.Length;

        using var response = await HttpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException(
                $"Could not store object {objectName} in the object store: {(int)response.StatusCode} {body}");
        }
    }

    private HttpRequestMessage CreateSignedRequest(HttpMethod method, string objectName, string payloadHash)
    {
        var now = DateTime.UtcNow;
        var amzDate = now.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
        var dateStamp = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var host = new Uri(Endpoint).Authority;
        var canonicalUri = $"/{Bucket}/{Uri.EscapeDataString(objectName)}";

        // Minimal AWS Signature Version 4: MinIO rejects anonymous writes/deletes, and the
        // gRPC media service caps a message at 4 MB.
        var canonicalHeaders = $"host:{host}\nx-amz-content-sha256:{payloadHash}\nx-amz-date:{amzDate}\n";
        const string signedHeaders = "host;x-amz-content-sha256;x-amz-date";
        var canonicalRequest = $"{method.Method}\n{canonicalUri}\n\n{canonicalHeaders}\n{signedHeaders}\n{payloadHash}";
        var scope = $"{dateStamp}/{Region}/s3/aws4_request";
        var stringToSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{scope}\n{Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest)))}";

        var signingKey = Hmac(Hmac(Hmac(Hmac(Encoding.UTF8.GetBytes($"AWS4{SecretKey}"), dateStamp), Region), "s3"),
            "aws4_request");
        var signature = Hex(Hmac(signingKey, stringToSign));

        var request = new HttpRequestMessage(method, $"{Endpoint}{canonicalUri}");
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("Authorization",
            $"AWS4-HMAC-SHA256 Credential={AccessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}");
        return request;
    }

    private static string BuildObjectName(long fileId, string? thumbSizeType)
    {
        return string.IsNullOrEmpty(thumbSizeType)
            ? fileId.ToString(CultureInfo.InvariantCulture)
            : $"{fileId.ToString(CultureInfo.InvariantCulture)}_{thumbSizeType}";
    }

    private async Task<(byte[]? Key, byte[]? Iv)> LoadEncryptionKeyAsync(long fileId)
    {
        var document = await mongoDatabase.GetCollection<BsonDocument>("eventflow-filereadmodel")
            .Find(Builders<BsonDocument>.Filter.Eq("FileId", fileId))
            .FirstOrDefaultAsync();

        if (document == null ||
            !document.TryGetValue("Key", out var key) || !key.IsBsonBinaryData ||
            !document.TryGetValue("Iv", out var iv) || !iv.IsBsonBinaryData)
        {
            return (null, null);
        }

        return (key.AsBsonBinaryData.Bytes, iv.AsBsonBinaryData.Bytes);
    }

    internal static async Task TransformCtrAsync(Stream source, Stream destination, byte[] key, byte[] iv,
        CancellationToken cancellationToken)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        aes.Key = key;
        using var encryptor = aes.CreateEncryptor();

        var counter = new byte[16];
        iv.CopyTo(counter, 0);
        var counterBlock = new byte[16];
        var keyStream = new byte[16];
        var buffer = new byte[BufferSize];

        int read;
        // Whole AES blocks per pass: a short read in the middle of the stream would otherwise restart
        // the keystream half a block early and corrupt everything after it.
        while ((read = await source.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false,
                   cancellationToken)) > 0)
        {
            for (var offset = 0; offset < read; offset += 16)
            {
                counter.CopyTo(counterBlock, 0);
                encryptor.TransformBlock(counterBlock, 0, counterBlock.Length, keyStream, 0);

                var count = Math.Min(16, read - offset);
                for (var i = 0; i < count; i++)
                {
                    buffer[offset + i] ^= keyStream[i];
                }

                IncrementCounter(counter);
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private static void IncrementCounter(Span<byte> counter)
    {
        for (var i = counter.Length - 1; i >= 0; i--)
        {
            if (++counter[i] != 0)
            {
                break;
            }
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Hex(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    private static byte[] Hmac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));

    private static string Hex(byte[] data) => Convert.ToHexString(data).ToLowerInvariant();
}
