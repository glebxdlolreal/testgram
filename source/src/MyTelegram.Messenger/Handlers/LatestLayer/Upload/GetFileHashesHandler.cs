using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Upload;
using MyTelegram.Messenger.Services.VideoProcessing;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Upload;

/// <summary>
/// Get SHA256 hashes for verifying downloaded files.
/// Reads from staged <c>file_parts</c> or falls back to <see cref="IStoredFileStorage"/> (MinIO),
/// honors <c>obj.Offset</c>, and computes standard 128 KB SHA-256 <see cref="TFileHash"/> chunks.
/// See https://corefork.telegram.org/method/upload.getFileHashes
/// </summary>
internal sealed class GetFileHashesHandler(
    IMongoDatabase database,
    IStoredFileStorage? storedFileStorage = null,
    ILogger<GetFileHashesHandler>? logger = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Upload.RequestGetFileHashes, TVector<MyTelegram.Schema.IFileHash>>
{
    private const int ChunkSize = CdnFileService.HashChunkSize;

    protected override async Task<TVector<MyTelegram.Schema.IFileHash>> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Upload.RequestGetFileHashes obj)
    {
        if (obj.Offset < 0)
        {
            RpcErrors.RpcErrors400.OffsetInvalid.ThrowRpcError();
        }

        // Extract file ID and optional thumb size from location
        var (fileId, thumbSize) = obj.Location switch
        {
            TInputDocumentFileLocation doc => (doc.Id, string.IsNullOrEmpty(doc.ThumbSize) ? null : doc.ThumbSize),
            TInputPhotoFileLocation photo => (photo.Id, string.IsNullOrEmpty(photo.ThumbSize) ? null : photo.ThumbSize),
            TInputPeerPhotoFileLocation peerPhoto => (peerPhoto.PhotoId, peerPhoto.Big ? "c" : "a"),
            TInputFileLocation file => (file.VolumeId, null),
            _ => (0L, (string?)null)
        };

        if (fileId == 0)
        {
            RpcErrors.RpcErrors400.LocationInvalid.ThrowRpcError();
        }

        // 1. Check staged file_parts first (for recently uploaded files without thumb variant).
        if (string.IsNullOrEmpty(thumbSize))
        {
            var partsCollection = database.GetCollection<BsonDocument>("file_parts");
            var partsFilter = Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("UserId", input.UserId),
                Builders<BsonDocument>.Filter.Eq("FileId", fileId)
            );
            var parts = await partsCollection.Find(partsFilter)
                .Sort(Builders<BsonDocument>.Sort.Ascending("FilePart"))
                .ToListAsync();

            if (parts.Count > 0)
            {
                using var ms = new MemoryStream();
                foreach (var part in parts)
                {
                    if (part.TryGetValue("Bytes", out var val) && val.IsBsonBinaryData)
                    {
                        var bytes = val.AsBsonBinaryData.Bytes;
                        ms.Write(bytes, 0, bytes.Length);
                    }
                }

                return ComputeChunkHashes(ms.ToArray(), obj.Offset);
            }
        }

        // 2. Fallback to stored object in MinIO via IStoredFileStorage (handles AES-CTR decryption).
        if (storedFileStorage != null)
        {
            var tempPath = Path.Combine(Path.GetTempPath(), $"file-hash-{fileId}-{Guid.NewGuid():N}.bin");
            try
            {
                if (await storedFileStorage.DownloadToFileAsync(fileId, tempPath, thumbSize) && File.Exists(tempPath))
                {
                    await using var stream = File.OpenRead(tempPath);
                    return await ComputeChunkHashesAsync(stream, obj.Offset);
                }
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Failed to compute file hashes from stored object {FileId}", fileId);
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
                    // Ignore cleanup failure.
                }
            }
        }

        return new TVector<MyTelegram.Schema.IFileHash>();
    }

    internal static TVector<MyTelegram.Schema.IFileHash> ComputeChunkHashes(ReadOnlySpan<byte> data, long offset)
    {
        var hashes = new TVector<MyTelegram.Schema.IFileHash>();
        if (offset >= data.Length)
        {
            return hashes;
        }

        var cursor = offset;
        while (cursor < data.Length)
        {
            var limit = (int)Math.Min(ChunkSize, data.Length - cursor);
            var hash = SHA256.HashData(data.Slice((int)cursor, limit));
            hashes.Add(new TFileHash
            {
                Offset = cursor,
                Limit = limit,
                Hash = hash
            });
            cursor += limit;
        }

        return hashes;
    }

    internal static async Task<TVector<MyTelegram.Schema.IFileHash>> ComputeChunkHashesAsync(Stream stream, long offset)
    {
        var hashes = new TVector<MyTelegram.Schema.IFileHash>();
        if (offset >= stream.Length)
        {
            return hashes;
        }

        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[ChunkSize];
        var cursor = offset;
        while (true)
        {
            var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false);
            if (read == 0)
            {
                break;
            }

            var hash = SHA256.HashData(buffer.AsSpan(0, read));
            hashes.Add(new TFileHash
            {
                Offset = cursor,
                Limit = read,
                Hash = hash
            });
            cursor += read;
        }

        return hashes;
    }
}
