using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.HistoryImport;
using System.Security.Cryptography;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Processing;

namespace MyTelegram.Messenger.Services.PaidMedia;

[BsonIgnoreExtraElements]
public sealed class PaidMediaDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;
    public long OwnerPeerId { get; set; }
    public int MsgId { get; set; }
    public long ChannelId { get; set; }
    public long SellerUserId { get; set; }
    public long SenderUserId { get; set; }
    public long StarsAmount { get; set; }
    public string? Payload { get; set; }
    public List<byte[]> ExtendedMedia { get; set; } = [];
    public List<long> BuyerUserIds { get; set; } = [];
    public int Date { get; set; }

    /// <summary>Destination peer type where this paid media was originally sent.</summary>
    public PeerType? ToPeerType { get; set; }

    /// <summary>Destination peer id where this paid media was originally sent.</summary>
    public long? ToPeerId { get; set; }

    /// <summary>
    /// True when posted to a broadcast channel (proceeds go to the channel's revenue balance, even if
    /// posted by a bot admin). Null on legacy rows written before bot non-channel support, which were
    /// exclusively broadcast channel posts.
    /// </summary>
    public bool? IsBroadcastChannel { get; set; }

    [BsonIgnore]
    public bool IsChannelPost => IsBroadcastChannel ?? (ChannelId != 0 && OwnerPeerId == ChannelId);

    [BsonIgnore]
    public long EffectiveSellerUserId => SellerUserId > 0 ? SellerUserId : SenderUserId;
}

/// <summary>
/// Links a forwarded paid-media message (especially a bot's non-channel paid media, whose
/// <c>MessageFwdHeader</c> carries no <c>channel_post</c> id) back to its canonical
/// <see cref="PaidMediaDocument"/>.
/// </summary>
[BsonIgnoreExtraElements]
public sealed class PaidMediaForwardDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;
    public string PaidMediaId { get; set; } = string.Empty;
    public int Date { get; set; }
}

public sealed record PaidMediaInvoiceContext(PaidMediaDocument Document, Peer DisplayPeer, int DisplayMsgId);

public static class PaidMediaHelper
{
    public const long DefaultMaxStarsAmount = 25000;
    public const long MaxStarsAmount = DefaultMaxStarsAmount;
    public const int MaxExtendedMediaCount = 10;
    public const int MaxPayloadBytes = 128;
    public const string CollectionName = "paid-media";
    public const string ForwardCollectionName = "paid-media-forwards";
    public const string ForwardAnchorCollectionName = "paid-media-forward-anchors";

    /// <summary>
    /// Minimal valid Telegram stripped JPEG thumbnail (type "i").
    /// TDLib (<c>MessageExtendedMedia.cpp</c>), Telegram-iOS (<c>TelegramExtendedMedia.swift</c>),
    /// tdesktop (<c>data_media_types.cpp</c>) and tweb (<c>generatePhotoForExtendedMediaPreview.ts</c>)
    /// only accept <c>photoStrippedSize</c> on <c>messageExtendedMediaPreview.thumb</c>; TDLib logs
    /// an error on <c>photoPathSize</c>.
    /// </summary>
    private static readonly byte[] PaidMediaFallbackStrippedThumb =
    [
        1, 24, 30, 197, 162, 138, 40, 0, 162, 138, 40, 0, 162, 138, 40, 0, 162, 138, 40, 3
    ];

    public static string MakeId(long ownerPeerId, int msgId) => $"{ownerPeerId}-{msgId}";

    public static TVector<IMessageExtendedMedia> ToRevealedExtendedMedia(IEnumerable<byte[]> mediaBytes)
    {
        return new TVector<IMessageExtendedMedia>(mediaBytes.Select(bytes =>
        {
            var memory = new ReadOnlyMemory<byte>(bytes);
            return (IMessageExtendedMedia)new TMessageExtendedMedia
            {
                Media = PreparePurchasedMedia(memory.Read<IMessageMedia>())
            };
        }).ToList());
    }

    public static TVector<IMessageMedia> ToTransactionExtendedMedia(IEnumerable<byte[]> mediaBytes)
    {
        return new TVector<IMessageMedia>(mediaBytes.Select(bytes =>
        {
            var memory = new ReadOnlyMemory<byte>(bytes);
            return PreparePurchasedMedia(memory.Read<IMessageMedia>());
        }).ToList());
    }

    public static IMessageMedia PreparePurchasedMedia(IMessageMedia media)
    {
        // Paid media has its own locked/unlocked presentation. If the original
        // uploaded photo/video carried a spoiler or TTL flag, Desktop keeps drawing
        // the already purchased media as a spoiler unless we strip those flags from
        // the revealed payload. Keep the stored bytes untouched; sanitize only the
        // object returned to clients and transaction history.
        switch (media)
        {
            case TMessageMediaPhoto photo:
                photo.Spoiler = false;
                photo.TtlSeconds = null;
                photo.Flags = photo.CalculateFlags();
                break;
            case TMessageMediaDocument document:
                document.Spoiler = false;
                document.TtlSeconds = null;
                document.Flags = document.CalculateFlags();
                break;
        }

        return media;
    }

    /// <summary>
    /// Pre-upload validation of each entry in <c>inputMediaPaidMedia.extended_media</c>.
    /// Only photos and plain videos (no TTL, stickers, audio, voice, round video notes or animated GIFs)
    /// are permitted. Saved media is validated again by <see cref="IsAllowedSavedMedia"/> once the
    /// file-server resolves existing photo/document references.
    /// </summary>
    public static bool IsAllowedInputMedia(IInputMedia? media)
    {
        switch (media)
        {
            case TInputMediaPhoto photo:
                return !photo.TtlSeconds.HasValue;
            case TInputMediaUploadedPhoto uploadedPhoto:
                return !uploadedPhoto.TtlSeconds.HasValue;
            case TInputMediaPhotoExternal photoExternal:
                return !photoExternal.TtlSeconds.HasValue;
            case TInputMediaDocument document:
                return !document.TtlSeconds.HasValue;
            case TInputMediaDocumentExternal documentExternal:
                return !documentExternal.TtlSeconds.HasValue;
            case TInputMediaUploadedDocument uploadedDoc:
                if (uploadedDoc.TtlSeconds.HasValue || uploadedDoc.ForceFile)
                {
                    return false;
                }

                var attrs = uploadedDoc.Attributes;
                if (attrs != null)
                {
                    foreach (var attr in attrs)
                    {
                        if (attr is TDocumentAttributeAnimated
                            or TDocumentAttributeSticker
                            or TDocumentAttributeCustomEmoji
                            or TDocumentAttributeAudio)
                        {
                            return false;
                        }

                        if (attr is TDocumentAttributeVideo { RoundMessage: true })
                        {
                            return false;
                        }
                    }

                    if (attrs.Any(a => a is TDocumentAttributeVideo))
                    {
                        return true;
                    }
                }

                return uploadedDoc.NosoundVideo
                       || (!string.IsNullOrEmpty(uploadedDoc.MimeType) &&
                           uploadedDoc.MimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase));
            default:
                return false;
        }
    }

    /// <summary>
    /// Post-save validation of each resolved <see cref="IMessageMedia"/> item inside paid media.
    /// Matches TDLib <c>MessageExtendedMedia::init_from_media</c> and <c>tweb/paidMediaGif.test.ts</c>:
    /// only photos and non-round, non-animated videos are allowed.
    /// </summary>
    public static bool IsAllowedSavedMedia(IMessageMedia? media)
    {
        switch (media)
        {
            case TMessageMediaPhoto { Photo: TPhoto, TtlSeconds: null }:
                return true;

            case TMessageMediaDocument { Document: TDocument doc, TtlSeconds: null, Voice: false, Round: false } mediaDoc:
                var attrs = doc.Attributes;
                if (attrs != null)
                {
                    foreach (var attr in attrs)
                    {
                        if (attr is TDocumentAttributeAnimated
                            or TDocumentAttributeSticker
                            or TDocumentAttributeCustomEmoji
                            or TDocumentAttributeAudio)
                        {
                            return false;
                        }

                        if (attr is TDocumentAttributeVideo { RoundMessage: true })
                        {
                            return false;
                        }
                    }

                    if (attrs.Any(a => a is TDocumentAttributeVideo))
                    {
                        return true;
                    }
                }

                return mediaDoc.Video
                       && !string.IsNullOrEmpty(doc.MimeType)
                       && doc.MimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);

            default:
                return false;
        }
    }

    public static IMessageExtendedMedia ToPreview(IMessageMedia media, byte[]? strippedThumb = null)
    {
        var preview = new TMessageExtendedMediaPreview();
        IEnumerable<IPhotoSize>? thumbs = null;

        if (media is TMessageMediaPhoto { Photo: TPhoto photo })
        {
            var size = photo.Sizes?.OfType<TPhotoSize>()
                .Where(x => x.W > 0 && x.H > 0)
                .OrderByDescending(x => (long)x.W * x.H)
                .FirstOrDefault();
            if (size != null)
            {
                preview.W = size.W;
                preview.H = size.H;
            }

            // VideoDuration MUST remain null for photos so flags.2 is 0.
            preview.VideoDuration = null;
            thumbs = photo.Sizes;
        }
        else if (media is TMessageMediaDocument { Document: TDocument doc })
        {
            var video = doc.Attributes?.OfType<TDocumentAttributeVideo>().FirstOrDefault();
            if (video != null)
            {
                if (video.W > 0 && video.H > 0)
                {
                    preview.W = video.W;
                    preview.H = video.H;
                }

                // Always set VideoDuration >= 0 for videos so flags.2 is 1 (Android MessageObject.isExtendedVideo).
                preview.VideoDuration = Math.Max(0, (int)Math.Ceiling(video.Duration));
            }
            else
            {
                preview.VideoDuration = 0;
            }

            thumbs = doc.Thumbs;
        }

        preview.Thumb = strippedThumb is { Length: > 3 }
            ? new TPhotoStrippedSize { Type = "i", Bytes = strippedThumb }
            : GetPaidMediaPreviewThumb(thumbs);
        preview.Flags = preview.CalculateFlags();
        return preview;
    }

    private static IPhotoSize GetPaidMediaPreviewThumb(IEnumerable<IPhotoSize>? sizes)
    {
        var existingStripped = sizes?.OfType<TPhotoStrippedSize>()
            .FirstOrDefault(s => s.Bytes.Length > 3);
        if (existingStripped != null)
        {
            return existingStripped;
        }

        return new TPhotoStrippedSize
        {
            Type = "i",
            Bytes = PaidMediaFallbackStrippedThumb
        };
    }

    public static async Task<byte[]?> TryCreatePreviewThumbFromUploadAsync(IMongoDatabase db, long userId, IInputMedia media)
    {
        var file = media switch
        {
            TInputMediaUploadedPhoto uploadedPhoto => uploadedPhoto.File,
            TInputMediaUploadedDocument { Thumb: not null } uploadedDocument => uploadedDocument.Thumb,
            TInputMediaUploadedDocument uploadedDocument => uploadedDocument.File,
            _ => null
        };

        if (file is not TInputFile and not TInputFileBig)
            return null;

        var uploadBytes = await UploadedFileReader.ReadAsync(db, userId, file);
        return uploadBytes == null ? null : TryCreateStrippedThumb(uploadBytes);
    }

    public static async Task<byte[]?> TryCreatePreviewThumbFromStoredMediaAsync(IMongoDatabase db, IMessageMedia media)
    {
        try
        {
            if (media is TMessageMediaPhoto { Photo: TPhoto photo })
            {
                var size = photo.Sizes?.OfType<TPhotoSize>()
                    .OrderByDescending(x => (long)x.W * x.H)
                    .FirstOrDefault();

                if (size == null)
                    return null;

                var bytes = await TryReadStoredFileBytesAsync(db, photo.Id, size.Type);
                return bytes == null ? null : TryCreateStrippedThumb(bytes);
            }

            if (media is TMessageMediaDocument { Document: TDocument document })
            {
                var thumb = document.Thumbs?.OfType<TPhotoSize>()
                    .OrderByDescending(x => (long)x.W * x.H)
                    .FirstOrDefault();

                if (thumb == null)
                    return null;

                var bytes = await TryReadStoredFileBytesAsync(db, document.Id, thumb.Type);
                return bytes == null ? null : TryCreateStrippedThumb(bytes);
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    /// <summary>
    /// Byte length of a stored media object, or null when it cannot be fetched.
    /// </summary>
    public static async Task<long?> TryGetStoredObjectLengthAsync(long fileId, string sizeType)
    {
        try
        {
            var endpoint = Environment.GetEnvironmentVariable("App__PaidMediaPreviewMinioEndpoint")
                ?? Environment.GetEnvironmentVariable("Minio__Endpoint")
                ?? "http://minio:9000";
            var bucket = Environment.GetEnvironmentVariable("App__PaidMediaPreviewMinioBucket")
                ?? Environment.GetEnvironmentVariable("Minio__BucketName")
                ?? "tg-files";

            if (!endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                endpoint = $"http://{endpoint}";
            }

            endpoint = endpoint.TrimEnd('/');
            var objectName = Uri.EscapeDataString($"{fileId}_{sizeType}");
            using var request = new HttpRequestMessage(HttpMethod.Head, $"{endpoint}/{bucket}/{objectName}");
            using var response = await PreviewHttpClient.SendAsync(request);
            return response.IsSuccessStatusCode ? response.Content.Headers.ContentLength : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Pixel dimensions of a stored media object, or null when it cannot be read or decoded.
    /// </summary>
    public static async Task<(int Width, int Height)?> TryGetStoredImageDimensionsAsync(
        IMongoDatabase db,
        IMessageMedia media)
    {
        var (fileId, sizeType) = media switch
        {
            TMessageMediaPhoto { Photo: TPhoto photo } => (
                photo.Id,
                photo.Sizes?.OfType<TPhotoSize>().OrderByDescending(x => (long)x.W * x.H).FirstOrDefault()?.Type),
            TMessageMediaDocument { Document: TDocument document } => (
                document.Id,
                document.Thumbs?.OfType<TPhotoSize>().OrderByDescending(x => (long)x.W * x.H).FirstOrDefault()?.Type),
            _ => (0L, null)
        };

        if (fileId == 0 || sizeType == null)
        {
            return null;
        }

        var bytes = await TryReadStoredFileBytesAsync(db, fileId, sizeType);
        if (bytes is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            using var image = Image.Load(bytes);
            return (image.Width, image.Height);
        }
        catch
        {
            return null;
        }
    }

    public static byte[]? TryCreateStrippedThumb(byte[] fileBytes)
    {
        try
        {
            using var image = Image.Load(fileBytes);
            var size = GetPreviewSize(image.Width, image.Height);
            image.Mutate(x => x.Resize(new ResizeOptions
            {
                Size = new Size(size.Width, size.Height),
                Mode = ResizeMode.Max
            }));

            using var jpegStream = new MemoryStream();
            image.Save(jpegStream, new JpegEncoder { Quality = 40 });
            var jpegBytes = jpegStream.ToArray();
            var payload = ExtractJpegScanPayload(jpegBytes);
            if (payload == null || payload.Length == 0)
                return null;

            var result = new byte[payload.Length + 3];
            result[0] = 1;
            result[1] = (byte)Math.Clamp(image.Height, 1, 255);
            result[2] = (byte)Math.Clamp(image.Width, 1, 255);
            Buffer.BlockCopy(payload, 0, result, 3, payload.Length);
            return result;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<byte[]?> TryReadStoredFileBytesAsync(IMongoDatabase db, long fileId, string? sizeType)
    {
        if (fileId == 0 || string.IsNullOrWhiteSpace(sizeType))
            return null;

        var fileDoc = await db.GetCollection<BsonDocument>("eventflow-filereadmodel")
            .Find(Builders<BsonDocument>.Filter.Eq("FileId", fileId))
            .FirstOrDefaultAsync();

        if (fileDoc == null ||
            !fileDoc.TryGetValue("Key", out var keyValue) || !keyValue.IsBsonBinaryData ||
            !fileDoc.TryGetValue("Iv", out var ivValue) || !ivValue.IsBsonBinaryData)
            return null;

        var encrypted = await TryDownloadStoredObjectAsync(fileId, sizeType);
        if (encrypted == null || encrypted.Length == 0)
            return null;

        var decrypted = new byte[encrypted.Length];
        AesCtrTransform(encrypted, decrypted, keyValue.AsBsonBinaryData.Bytes, ivValue.AsBsonBinaryData.Bytes);
        return decrypted;
    }

    private static async Task<byte[]?> TryDownloadStoredObjectAsync(long fileId, string sizeType)
    {
        try
        {
            var endpoint = Environment.GetEnvironmentVariable("App__PaidMediaPreviewMinioEndpoint")
                ?? Environment.GetEnvironmentVariable("Minio__Endpoint")
                ?? "http://minio:9000";
            var bucket = Environment.GetEnvironmentVariable("App__PaidMediaPreviewMinioBucket")
                ?? Environment.GetEnvironmentVariable("Minio__BucketName")
                ?? "tg-files";

            if (!endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                endpoint = $"http://{endpoint}";
            }

            endpoint = endpoint.TrimEnd('/');
            var objectName = Uri.EscapeDataString($"{fileId}_{sizeType}");
            using var response = await PreviewHttpClient.GetAsync($"{endpoint}/{bucket}/{objectName}");
            if (!response.IsSuccessStatusCode)
                return null;

            return await response.Content.ReadAsByteArrayAsync();
        }
        catch
        {
            return null;
        }
    }

    private static void AesCtrTransform(ReadOnlySpan<byte> input, Span<byte> output, byte[] key, byte[] iv)
    {
        if (key is not { Length: 32 } || iv is not { Length: 16 })
            return;

        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        aes.Key = key;

        using var encryptor = aes.CreateEncryptor();
        Span<byte> counter = stackalloc byte[16];
        iv.CopyTo(counter);

        var keyStream = new byte[16];
        var counterBlock = new byte[16];
        var offset = 0;
        while (offset < input.Length)
        {
            counter.CopyTo(counterBlock);
            encryptor.TransformBlock(counterBlock, 0, counterBlock.Length, keyStream, 0);
            var count = Math.Min(16, input.Length - offset);
            for (var i = 0; i < count; i++)
                output[offset + i] = (byte)(input[offset + i] ^ keyStream[i]);

            IncrementCounter(counter);
            offset += count;
        }
    }

    private static void IncrementCounter(Span<byte> counter)
    {
        for (var i = counter.Length - 1; i >= 0; i--)
        {
            if (++counter[i] != 0)
                break;
        }
    }

    private static readonly HttpClient PreviewHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    private static (int Width, int Height) GetPreviewSize(int width, int height)
    {
        if (width <= 0 || height <= 0)
            return (1, 1);

        const int maxSide = 40;
        var ratio = Math.Min((double)maxSide / width, (double)maxSide / height);
        if (ratio > 1)
            ratio = 1;

        return (Math.Clamp((int)Math.Round(width * ratio), 1, 255), Math.Clamp((int)Math.Round(height * ratio), 1, 255));
    }

    private static byte[]? ExtractJpegScanPayload(byte[] jpegBytes)
    {
        var scanStart = -1;
        for (var i = 0; i < jpegBytes.Length - 1; i++)
        {
            if (jpegBytes[i] == 0xff && jpegBytes[i + 1] == 0xda)
            {
                if (i + 4 > jpegBytes.Length)
                    return null;

                var segmentLength = (jpegBytes[i + 2] << 8) | jpegBytes[i + 3];
                scanStart = i + 2 + segmentLength;
                break;
            }
        }

        if (scanStart < 0 || scanStart >= jpegBytes.Length)
            return null;

        var end = -1;
        for (var i = jpegBytes.Length - 2; i > scanStart; i--)
        {
            if (jpegBytes[i] == 0xff && jpegBytes[i + 1] == 0xd9)
            {
                end = i;
                break;
            }
        }

        if (end <= scanStart)
            return null;

        return jpegBytes[scanStart..end];
    }

    public static async Task<PaidMediaDocument?> FindByIdAsync(IMongoDatabase db, string id)
    {
        if (string.IsNullOrEmpty(id))
            return null;

        return await db.GetCollection<PaidMediaDocument>(CollectionName)
            .Find(x => x.Id == id)
            .FirstOrDefaultAsync();
    }

    public static async Task<PaidMediaDocument?> FindAsync(IMongoDatabase db, long ownerPeerId, int msgId)
    {
        return await FindByIdAsync(db, MakeId(ownerPeerId, msgId));
    }

    public static async Task<PaidMediaForwardDocument?> FindForwardAliasAsync(IMongoDatabase db, long ownerPeerId, int msgId)
    {
        var id = MakeId(ownerPeerId, msgId);
        return await db.GetCollection<PaidMediaForwardDocument>(ForwardCollectionName)
            .Find(x => x.Id == id)
            .FirstOrDefaultAsync();
    }

    public static async Task SaveForwardAliasAsync(IMongoDatabase db, long ownerPeerId, int msgId, string paidMediaId)
    {
        var id = MakeId(ownerPeerId, msgId);
        if (id == paidMediaId)
            return;

        await db.GetCollection<PaidMediaForwardDocument>(ForwardCollectionName).ReplaceOneAsync(
            x => x.Id == id,
            new PaidMediaForwardDocument
            {
                Id = id,
                PaidMediaId = paidMediaId,
                Date = DateTime.UtcNow.ToTimestamp()
            },
            new ReplaceOptions { IsUpsert = true });
    }

    /// <summary>
    /// Stores a short-lived mapping from a forward request's <c>random_id</c> to the canonical
    /// <see cref="PaidMediaDocument.Id"/> so the query server can anchor forwarded copies of
    /// non-channel (bot) paid media whose <c>MessageFwdHeader</c> carries no <c>channel_post</c>.
    /// </summary>
    public static async Task SaveForwardAnchorAsync(IMongoDatabase db, long randomId, string paidMediaId)
    {
        if (randomId == 0 || string.IsNullOrEmpty(paidMediaId))
            return;

        var col = db.GetCollection<BsonDocument>(ForwardAnchorCollectionName);
        await col.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", randomId),
            new BsonDocument
            {
                ["_id"] = randomId,
                ["PaidMediaId"] = paidMediaId,
                ["CreatedAt"] = DateTime.UtcNow
            },
            new ReplaceOptions { IsUpsert = true });
    }

    public static async Task<string?> FindForwardAnchorAsync(IMongoDatabase db, long randomId)
    {
        if (randomId == 0)
            return null;

        var doc = await db.GetCollection<BsonDocument>(ForwardAnchorCollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("_id", randomId))
            .FirstOrDefaultAsync();

        return doc != null && doc.TryGetValue("PaidMediaId", out var val) && val.IsString
            ? val.AsString
            : null;
    }

    /// <summary>
    /// Synchronously resolves the subset of <paramref name="channelIds"/> where <paramref name="userId"/>
    /// is the creator or an administrator, in a single batched MongoDB query.
    /// </summary>
    public static HashSet<long> LoadAdminChannelIds(
        IMongoDatabase db,
        long userId,
        IEnumerable<long> channelIds)
    {
        var result = new HashSet<long>();
        if (userId <= 0)
            return result;

        var distinct = channelIds.Where(id => id > 0).Distinct().ToList();
        if (distinct.Count == 0)
            return result;

        try
        {
            var col = db.GetCollection<BsonDocument>("eventflow-channelreadmodel");
            var projection = Builders<BsonDocument>.Projection
                .Include("ChannelId")
                .Include("CreatorId")
                .Include("AdminList");
            var docs = col.Find(Builders<BsonDocument>.Filter.In("ChannelId", distinct))
                .Project(projection)
                .ToList();

            foreach (var doc in docs)
            {
                var channelId = GetInt64(doc, "ChannelId") ?? 0;
                if (channelId <= 0)
                    continue;

                if (GetInt64(doc, "CreatorId") == userId)
                {
                    result.Add(channelId);
                    continue;
                }

                if (doc.TryGetValue("AdminList", out var adminListVal) && adminListVal.IsBsonArray)
                {
                    foreach (var entry in adminListVal.AsBsonArray)
                    {
                        if (entry.IsBsonDocument && GetInt64(entry.AsBsonDocument, "UserId") == userId)
                        {
                            result.Add(channelId);
                            break;
                        }
                    }
                }
            }
        }
        catch
        {
            // Do not break message rendering if channel admin lookup fails on mocked DBs.
        }

        return result;
    }

    public static async Task<PaidMediaInvoiceContext?> ResolveInvoiceAsync(
        IMongoDatabase db,
        IPeerHelper peerHelper,
        IRequestInput input,
        TInputInvoiceMessage invoiceMessage)
    {
        var displayPeer = peerHelper.GetPeer(invoiceMessage.Peer, input.UserId);
        return await ResolveMessageAsync(db, displayPeer, input.UserId, invoiceMessage.MsgId);
    }

    public static async Task<PaidMediaInvoiceContext?> ResolveMessageAsync(
        IMongoDatabase db,
        Peer displayPeer,
        long currentUserId,
        int msgId)
    {
        var ownerPeerId = GetReadModelOwnerPeerId(displayPeer, currentUserId);

        var direct = await FindAsync(db, ownerPeerId, msgId);
        if (direct != null)
            return new PaidMediaInvoiceContext(direct, displayPeer, msgId);

        var directAlias = await FindForwardAliasAsync(db, ownerPeerId, msgId);
        if (directAlias != null)
        {
            var aliasedDoc = await FindByIdAsync(db, directAlias.PaidMediaId);
            if (aliasedDoc != null)
                return new PaidMediaInvoiceContext(aliasedDoc, displayPeer, msgId);
        }

        var messageDoc = await FindMessageDocumentAsync(db, displayPeer, currentUserId, msgId);
        if (messageDoc == null || !IsPaidMediaMessage(messageDoc))
            return null;

        foreach (var candidate in GetOriginalMessageCandidates(messageDoc))
        {
            var doc = await FindAsync(db, candidate.PeerId, candidate.MsgId);
            if (doc != null)
                return new PaidMediaInvoiceContext(doc, displayPeer, msgId);

            var alias = await FindForwardAliasAsync(db, candidate.PeerId, candidate.MsgId);
            if (alias != null)
            {
                var aliasedDoc = await FindByIdAsync(db, alias.PaidMediaId);
                if (aliasedDoc != null)
                    return new PaidMediaInvoiceContext(aliasedDoc, displayPeer, msgId);
            }
        }

        return null;
    }

    /// <summary>
    /// Synchronously resolves all paid-media documents for a batch of <see cref="IMessageReadModel"/> rows
    /// in at most two batched MongoDB queries (zero N+1 lookups).
    /// Keyed by <c>MakeId(readModel.OwnerPeerId, readModel.MessageId)</c>.
    /// </summary>
    public static Dictionary<string, PaidMediaDocument> ResolveBatchForReadModels(
        IMongoDatabase db,
        IReadOnlyCollection<IMessageReadModel> readModels)
    {
        var result = new Dictionary<string, PaidMediaDocument>(StringComparer.Ordinal);
        if (readModels.Count == 0)
            return result;

        var candidateMap = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var allCandidateIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rm in readModels)
        {
            if (!IsPaidMediaReadModel(rm))
                continue;

            var key = MakeId(rm.OwnerPeerId, rm.MessageId);
            var candidates = GetCandidateIds(rm);
            candidateMap[key] = candidates;
            foreach (var c in candidates)
            {
                allCandidateIds.Add(c);
            }
        }

        if (allCandidateIds.Count == 0)
            return result;

        var paidMediaCol = db.GetCollection<PaidMediaDocument>(CollectionName);
        var directDocs = paidMediaCol
            .Find(Builders<PaidMediaDocument>.Filter.In(x => x.Id, allCandidateIds))
            .ToList()
            .ToDictionary(x => x.Id, StringComparer.Ordinal);

        var unresolvedCandidateIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, candidates) in candidateMap)
        {
            PaidMediaDocument? matched = null;
            foreach (var c in candidates)
            {
                if (directDocs.TryGetValue(c, out matched))
                    break;
            }

            if (matched != null)
            {
                result[key] = matched;
            }
            else
            {
                foreach (var c in candidates)
                {
                    unresolvedCandidateIds.Add(c);
                }
            }
        }

        if (unresolvedCandidateIds.Count > 0)
        {
            var aliasMap = db.GetCollection<PaidMediaForwardDocument>(ForwardCollectionName)
                .Find(Builders<PaidMediaForwardDocument>.Filter.In(x => x.Id, unresolvedCandidateIds))
                .ToList()
                .ToDictionary(x => x.Id, x => x.PaidMediaId, StringComparer.Ordinal);

            var missingCanonicalIds = aliasMap.Values
                .Where(id => !directDocs.ContainsKey(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (missingCanonicalIds.Count > 0)
            {
                var extraDocs = paidMediaCol
                    .Find(Builders<PaidMediaDocument>.Filter.In(x => x.Id, missingCanonicalIds))
                    .ToList();
                foreach (var doc in extraDocs)
                {
                    directDocs[doc.Id] = doc;
                }
            }

            foreach (var (key, candidates) in candidateMap)
            {
                if (result.ContainsKey(key))
                    continue;

                foreach (var c in candidates)
                {
                    if (aliasMap.TryGetValue(c, out var canonicalId) &&
                        directDocs.TryGetValue(canonicalId, out var doc))
                    {
                        result[key] = doc;
                        break;
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Synchronously resolves the canonical <see cref="PaidMediaDocument"/> for a live <see cref="MessageItem"/>
    /// (used when rendering immediate updates, edits, forwards, and scheduled posts).
    /// </summary>
    public static PaidMediaDocument? ResolveForMessageItem(IMongoDatabase db, MessageItem item)
    {
        var candidates = GetCandidateIds(item);
        if (candidates.Count == 0)
            return null;

        var paidMediaCol = db.GetCollection<PaidMediaDocument>(CollectionName);
        var docs = paidMediaCol
            .Find(Builders<PaidMediaDocument>.Filter.In(x => x.Id, candidates))
            .ToList()
            .ToDictionary(x => x.Id, StringComparer.Ordinal);

        foreach (var c in candidates)
        {
            if (docs.TryGetValue(c, out var doc))
                return doc;
        }

        var alias = db.GetCollection<PaidMediaForwardDocument>(ForwardCollectionName)
            .Find(Builders<PaidMediaForwardDocument>.Filter.In(x => x.Id, candidates))
            .FirstOrDefault();

        if (alias != null)
        {
            return paidMediaCol.Find(x => x.Id == alias.PaidMediaId).FirstOrDefault();
        }

        return null;
    }

    public static List<string> GetCandidateIds(IMessageReadModel readModel)
    {
        var list = new List<string>(6);
        AddUnique(list, readModel.OwnerPeerId, readModel.MessageId);

        if (readModel.SenderPeerId > 0 && readModel.SenderMessageId > 0)
            AddUnique(list, readModel.SenderPeerId, readModel.SenderMessageId);

        if (readModel.PostChannelId is > 0 && readModel.PostMessageId is > 0)
            AddUnique(list, readModel.PostChannelId.Value, readModel.PostMessageId.Value);

        if (readModel.FwdHeader != null)
        {
            if (readModel.FwdHeader.SavedFromPeer is { PeerId: > 0 } savedPeer &&
                readModel.FwdHeader.SavedFromMsgId is > 0)
            {
                AddUnique(list, savedPeer.PeerId, readModel.FwdHeader.SavedFromMsgId.Value);
            }

            if (readModel.FwdHeader.FromId is { PeerId: > 0 } fromPeer &&
                readModel.FwdHeader.ChannelPost is > 0)
            {
                AddUnique(list, fromPeer.PeerId, readModel.FwdHeader.ChannelPost.Value);
            }
        }

        return list;
    }

    public static List<string> GetCandidateIds(MessageItem item)
    {
        var list = new List<string>(6);
        AddUnique(list, item.OwnerPeer.PeerId, item.MessageId);

        if (item.PostChannelId is > 0 && item.PostMessageId is > 0)
            AddUnique(list, item.PostChannelId.Value, item.PostMessageId.Value);

        if (item.FwdHeader != null)
        {
            if (item.FwdHeader.SavedFromPeer is { PeerId: > 0 } savedPeer &&
                item.FwdHeader.SavedFromMsgId is > 0)
            {
                AddUnique(list, savedPeer.PeerId, item.FwdHeader.SavedFromMsgId.Value);
            }

            if (item.FwdHeader.FromId is { PeerId: > 0 } fromPeer &&
                item.FwdHeader.ChannelPost is > 0)
            {
                AddUnique(list, fromPeer.PeerId, item.FwdHeader.ChannelPost.Value);
            }
        }

        return list;
    }

    private static void AddUnique(List<string> list, long peerId, int msgId)
    {
        if (peerId == 0 || msgId <= 0)
            return;

        var id = MakeId(peerId, msgId);
        if (!list.Contains(id, StringComparer.Ordinal))
            list.Add(id);
    }

    private static bool IsPaidMediaReadModel(IMessageReadModel readModel)
    {
        if (readModel.Media2 is TMessageMediaPaidMedia)
            return true;

        if (readModel.Media is { Length: > 0 } bytes)
        {
            try
            {
                var buffer = new ReadOnlyMemory<byte>(bytes);
                return buffer.Read<IMessageMedia>() is TMessageMediaPaidMedia;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// In MyTelegram, only channel/supergroup messages are stored under <c>OwnerPeerId = channelId</c>.
    /// Private chats, Saved Messages and basic groups store each participant's copy under
    /// <c>OwnerPeerId = currentUserId</c> (matching <c>BotInvoiceHelper.ResolveMessageAsync</c>).
    /// </summary>
    public static long GetReadModelOwnerPeerId(Peer peer, long currentUserId)
    {
        return peer.PeerType == PeerType.Channel ? peer.PeerId : currentUserId;
    }

    private static async Task<BsonDocument?> FindMessageDocumentAsync(IMongoDatabase db, Peer displayPeer, long currentUserId, int msgId)
    {
        var collection = db.GetCollection<BsonDocument>("eventflow-messagereadmodel");
        var messageIdFilter = Builders<BsonDocument>.Filter.Eq("MessageId", msgId);
        var ownerPeerId = GetReadModelOwnerPeerId(displayPeer, currentUserId);

        if (displayPeer.PeerType == PeerType.Channel)
        {
            var channelFilter = Builders<BsonDocument>.Filter.Or(
                Builders<BsonDocument>.Filter.Eq("OwnerPeerId", ownerPeerId),
                Builders<BsonDocument>.Filter.Eq("ToPeerId", ownerPeerId));
            return await collection.Find(Builders<BsonDocument>.Filter.And(messageIdFilter, channelFilter))
                .FirstOrDefaultAsync();
        }

        var ownCopy = await collection.Find(Builders<BsonDocument>.Filter.And(
                messageIdFilter,
                Builders<BsonDocument>.Filter.Eq("OwnerPeerId", ownerPeerId)))
            .FirstOrDefaultAsync();
        if (ownCopy != null)
            return ownCopy;

        if (displayPeer.PeerType == PeerType.Chat)
        {
            return await collection.Find(Builders<BsonDocument>.Filter.And(
                    messageIdFilter,
                    Builders<BsonDocument>.Filter.Eq("OwnerPeerId", displayPeer.PeerId)))
                .FirstOrDefaultAsync();
        }

        return null;
    }

    private static IEnumerable<(long PeerId, int MsgId)> GetOriginalMessageCandidates(BsonDocument messageDoc)
    {
        var senderPeerId = GetInt64(messageDoc, "SenderPeerId");
        var senderMessageId = GetInt32(messageDoc, "SenderMessageId");
        if (senderPeerId is > 0 && senderMessageId is > 0)
            yield return (senderPeerId.Value, senderMessageId.Value);

        var postChannelId = GetInt64(messageDoc, "PostChannelId");
        var postMessageId = GetInt32(messageDoc, "PostMessageId");
        if (postChannelId is > 0 && postMessageId is > 0)
            yield return (postChannelId.Value, postMessageId.Value);

        var savedPeerId = GetInt64(messageDoc, "SavedFromPeerId");
        var savedMsgId = GetInt32(messageDoc, "SavedFromMsgId");
        if (savedPeerId is > 0 && savedMsgId is > 0)
            yield return (savedPeerId.Value, savedMsgId.Value);

        if (messageDoc.TryGetValue("FwdHeader", out var fwdHeaderValue) && fwdHeaderValue.IsBsonDocument)
        {
            var fwdHeader = fwdHeaderValue.AsBsonDocument;
            var savedFromPeer = GetNestedPeerId(fwdHeader, "SavedFromPeer");
            var savedFromMsgId = GetInt32(fwdHeader, "SavedFromMsgId");
            if (savedFromPeer is > 0 && savedFromMsgId is > 0)
                yield return (savedFromPeer.Value, savedFromMsgId.Value);

            var fromPeer = GetNestedPeerId(fwdHeader, "FromId");
            var channelPost = GetInt32(fwdHeader, "ChannelPost");
            if (fromPeer is > 0 && channelPost is > 0)
                yield return (fromPeer.Value, channelPost.Value);
        }
    }

    private static bool IsPaidMediaMessage(BsonDocument messageDoc)
    {
        if (messageDoc.TryGetValue("Media2", out var media2) && media2.IsBsonDocument)
        {
            var mediaDoc = media2.AsBsonDocument;
            return mediaDoc.TryGetValue("_t", out var typeValue) && typeValue.IsString && typeValue.AsString == nameof(TMessageMediaPaidMedia);
        }

        if (!messageDoc.TryGetValue("Media", out var media) || media.IsBsonNull || !media.IsBsonBinaryData)
            return false;

        try
        {
            var mediaBuffer = new ReadOnlyMemory<byte>(media.AsBsonBinaryData.Bytes);
            return mediaBuffer.Read<IMessageMedia>() is TMessageMediaPaidMedia;
        }
        catch
        {
            return false;
        }
    }

    private static long? GetNestedPeerId(BsonDocument doc, string name)
    {
        if (!doc.TryGetValue(name, out var value) || !value.IsBsonDocument)
            return null;

        return GetInt64(value.AsBsonDocument, "PeerId");
    }

    private static long? GetInt64(BsonDocument doc, string name)
    {
        if (!doc.TryGetValue(name, out var value) || value.IsBsonNull)
            return null;

        return value.BsonType switch
        {
            BsonType.Int64 => value.AsInt64,
            BsonType.Int32 => value.AsInt32,
            _ => null
        };
    }

    private static int? GetInt32(BsonDocument doc, string name)
    {
        if (!doc.TryGetValue(name, out var value) || value.IsBsonNull)
            return null;

        return value.BsonType switch
        {
            BsonType.Int32 => value.AsInt32,
            BsonType.Int64 => checked((int)value.AsInt64),
            _ => null
        };
    }

    public static bool IsPurchasedBy(PaidMediaDocument doc, long userId)
    {
        if (userId <= 0)
            return false;

        return doc.SenderUserId == userId
               || doc.SellerUserId == userId
               || doc.BuyerUserIds.Contains(userId);
    }

    /// <summary>
    /// Atomically adds <paramref name="userId"/> to <c>BuyerUserIds</c> only if not already present.
    /// Returns false when the user already owns this paid media (prevents double-spend races).
    /// </summary>
    public static async Task<bool> TryClaimPurchaseAsync(IMongoDatabase db, string paidMediaId, long userId)
    {
        var filter = Builders<PaidMediaDocument>.Filter.And(
            Builders<PaidMediaDocument>.Filter.Eq(x => x.Id, paidMediaId),
            Builders<PaidMediaDocument>.Filter.Ne(x => x.SenderUserId, userId),
            Builders<PaidMediaDocument>.Filter.Ne(x => x.SellerUserId, userId),
            Builders<PaidMediaDocument>.Filter.Not(
                Builders<PaidMediaDocument>.Filter.AnyEq(x => x.BuyerUserIds, userId)));

        var result = await db.GetCollection<PaidMediaDocument>(CollectionName).UpdateOneAsync(
            filter,
            Builders<PaidMediaDocument>.Update.AddToSet(x => x.BuyerUserIds, userId));

        return result.ModifiedCount > 0;
    }

    public static async Task ReleasePurchaseClaimAsync(IMongoDatabase db, string paidMediaId, long userId)
    {
        await db.GetCollection<PaidMediaDocument>(CollectionName).UpdateOneAsync(
            x => x.Id == paidMediaId,
            Builders<PaidMediaDocument>.Update.Pull(x => x.BuyerUserIds, userId));
    }

    public static async Task MarkPurchasedAsync(IMongoDatabase db, PaidMediaDocument doc, long userId)
    {
        await db.GetCollection<PaidMediaDocument>(CollectionName).UpdateOneAsync(
            x => x.Id == doc.Id,
            Builders<PaidMediaDocument>.Update.AddToSet(x => x.BuyerUserIds, userId));
    }
}
