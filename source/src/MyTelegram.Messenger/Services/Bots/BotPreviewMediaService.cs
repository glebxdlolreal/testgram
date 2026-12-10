using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>
/// Shared MongoDB storage and media processing for Main Mini App previews
/// (<c>bots.addPreviewMedia</c>, <c>getPreviewMedias</c>, <c>getPreviewInfo</c>,
/// <c>editPreviewMedia</c>, <c>deletePreviewMedia</c>, <c>reorderPreviewMedias</c>).
/// Unifies all writes on <c>BotUserId</c> while transparently reading legacy <c>BotId</c> rows.
/// </summary>
public interface IBotPreviewMediaService
{
    Task<IBotPreviewMedia> AddAsync(IRequestInput input, long botUserId, string? langCode, IInputMedia inputMedia);

    Task<TVector<IBotPreviewMedia>> GetForViewerAsync(long botUserId, string? preferredLangCode);

    Task<(TVector<IBotPreviewMedia> Media, TVector<string> LangCodes)> GetPreviewInfoAsync(long botUserId, string? langCode);

    Task<IBotPreviewMedia> EditAsync(IRequestInput input, long botUserId, string? langCode, IInputMedia existingMedia, IInputMedia newMedia);

    Task DeleteAsync(long botUserId, string? langCode, IReadOnlyList<IInputMedia> medias);

    Task ReorderAsync(long botUserId, string? langCode, IReadOnlyList<IInputMedia> orderedMedias);
}

public sealed class BotPreviewMediaService(
    IMongoDatabase mongoDatabase,
    IMediaHelper mediaHelper,
    IFileReferenceHelper fileReferenceHelper,
    IAppConfigHelper? appConfigHelper = null) : IBotPreviewMediaService, ITransientDependency
{
    public const string CollectionName = "bot_preview_media";
    private const int MaxPreviewsPerLang = 12;

    public async Task<IBotPreviewMedia> AddAsync(
        IRequestInput input,
        long botUserId,
        string? langCode,
        IInputMedia inputMedia)
    {
        var normalizedLang = NormalizeLangCode(langCode);
        var savedMedia = await SaveAndValidatePreviewMediaAsync(input, inputMedia);
        var (mediaType, mediaId, accessHash) = ExtractSavedMediaInfo(savedMedia);

        var collection = GetCollection();
        var existingDocs = await FindByBotAndLangAsync(collection, botUserId, normalizedLang);
        var maxPreviews = appConfigHelper?.GetInt32Value("bot_preview_medias_max", MaxPreviewsPerLang) ?? MaxPreviewsPerLang;
        if (existingDocs.Count >= maxPreviews)
        {
            RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();
        }

        var nextOrder = existingDocs.Count == 0
            ? 0
            : existingDocs.Max(d => GetOrder(d, 0)) + 1;

        var date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var doc = BuildDocument(botUserId, normalizedLang, mediaType, mediaId, accessHash, savedMedia, nextOrder, date);
        await collection.InsertOneAsync(doc);

        return new TBotPreviewMedia
        {
            Date = date,
            Media = RefreshFileReference(savedMedia)
        };
    }

    public async Task<TVector<IBotPreviewMedia>> GetForViewerAsync(long botUserId, string? preferredLangCode)
    {
        var collection = GetCollection();
        var allDocs = await collection.Find(BuildBotFilter(botUserId)).ToListAsync();
        if (allDocs.Count == 0)
        {
            return new TVector<IBotPreviewMedia>();
        }

        var candidates = BuildLanguageFallbackChain(preferredLangCode);
        List<BsonDocument>? chosen = null;

        foreach (var candidate in candidates)
        {
            var matched = allDocs
                .Where(d => string.Equals(GetLangCode(d), candidate, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matched.Count > 0)
            {
                chosen = matched;
                break;
            }
        }

        chosen ??= allDocs;
        return ToPreviewVector(chosen);
    }

    public async Task<(TVector<IBotPreviewMedia> Media, TVector<string> LangCodes)> GetPreviewInfoAsync(
        long botUserId,
        string? langCode)
    {
        var normalizedLang = NormalizeLangCode(langCode);
        var collection = GetCollection();
        var allDocs = await collection.Find(BuildBotFilter(botUserId)).ToListAsync();

        var langDocs = allDocs
            .Where(d => string.Equals(GetLangCode(d), normalizedLang, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var langCodes = allDocs
            .Select(GetLangCode)
            .Where(l => !string.IsNullOrEmpty(l))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(l => l, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return (ToPreviewVector(langDocs), new TVector<string>(langCodes));
    }

    public async Task<IBotPreviewMedia> EditAsync(
        IRequestInput input,
        long botUserId,
        string? langCode,
        IInputMedia existingMedia,
        IInputMedia newMedia)
    {
        var normalizedLang = NormalizeLangCode(langCode);
        var (existingType, existingId) = ExtractInputMediaIdentifier(existingMedia);

        var collection = GetCollection();
        var existingDocs = await FindByBotAndLangAsync(collection, botUserId, normalizedLang);
        var targetDoc = FindMatchingDoc(existingDocs, existingType, existingId);
        if (targetDoc == null)
        {
            RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();
            return null!;
        }

        var savedMedia = await SaveAndValidatePreviewMediaAsync(input, newMedia);
        var (newType, newId, newAccessHash) = ExtractSavedMediaInfo(savedMedia);
        var date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var order = GetOrder(targetDoc, existingDocs.IndexOf(targetDoc));

        var update = Builders<BsonDocument>.Update
            .Set("BotUserId", botUserId)
            .Unset("BotId")
            .Set("LangCode", normalizedLang)
            .Set("MediaType", newType)
            .Set("MediaId", newId)
            .Set("AccessHash", newAccessHash)
            .Set("MediaBytes", new BsonBinaryData(savedMedia.ToBytes()))
            .Set("Order", order)
            .Set("Date", date)
            .Set("UpdatedAt", DateTime.UtcNow);

        if (newType == "photo")
        {
            update = update.Set("PhotoId", newId).Unset("DocumentId");
        }
        else
        {
            update = update.Set("DocumentId", newId).Unset("PhotoId");
        }

        await collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", targetDoc["_id"]),
            update);

        return new TBotPreviewMedia
        {
            Date = date,
            Media = RefreshFileReference(savedMedia)
        };
    }

    public async Task DeleteAsync(long botUserId, string? langCode, IReadOnlyList<IInputMedia> medias)
    {
        var normalizedLang = NormalizeLangCode(langCode);
        if (medias.Count == 0)
        {
            return;
        }

        var targets = new List<(string MediaType, long MediaId)>(medias.Count);
        foreach (var media in medias)
        {
            targets.Add(ExtractInputMediaIdentifier(media));
        }

        var collection = GetCollection();
        var existingDocs = await FindByBotAndLangAsync(collection, botUserId, normalizedLang);

        var idsToDelete = new List<BsonValue>();
        foreach (var (mediaType, mediaId) in targets)
        {
            var matched = FindMatchingDoc(existingDocs, mediaType, mediaId);
            if (matched != null && !idsToDelete.Contains(matched["_id"]))
            {
                idsToDelete.Add(matched["_id"]);
            }
        }

        if (idsToDelete.Count > 0)
        {
            await collection.DeleteManyAsync(Builders<BsonDocument>.Filter.In("_id", idsToDelete));
        }

        // Re-pack remaining order indices deterministically.
        var remaining = SortDocs(existingDocs.Where(d => !idsToDelete.Contains(d["_id"])).ToList());
        for (var i = 0; i < remaining.Count; i++)
        {
            var doc = remaining[i];
            if (GetOrder(doc, -1) != i || !doc.Contains("BotUserId"))
            {
                await collection.UpdateOneAsync(
                    Builders<BsonDocument>.Filter.Eq("_id", doc["_id"]),
                    Builders<BsonDocument>.Update
                        .Set("BotUserId", botUserId)
                        .Unset("BotId")
                        .Set("Order", i)
                        .Set("UpdatedAt", DateTime.UtcNow));
            }
        }
    }

    public async Task ReorderAsync(long botUserId, string? langCode, IReadOnlyList<IInputMedia> orderedMedias)
    {
        var normalizedLang = NormalizeLangCode(langCode);
        var collection = GetCollection();
        var existingDocs = SortDocs(await FindByBotAndLangAsync(collection, botUserId, normalizedLang));

        var assignedIds = new HashSet<BsonValue>();
        var orderedDocs = new List<BsonDocument>(existingDocs.Count);

        foreach (var inputMedia in orderedMedias)
        {
            var (mediaType, mediaId) = ExtractInputMediaIdentifier(inputMedia);
            var matched = FindMatchingDoc(existingDocs, mediaType, mediaId);
            if (matched == null)
            {
                RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();
                return;
            }

            if (assignedIds.Add(matched["_id"]))
            {
                orderedDocs.Add(matched);
            }
        }

        // Keep any remaining items after the explicitly ordered items in their previous relative order.
        foreach (var doc in existingDocs)
        {
            if (assignedIds.Add(doc["_id"]))
            {
                orderedDocs.Add(doc);
            }
        }

        for (var i = 0; i < orderedDocs.Count; i++)
        {
            await collection.UpdateOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", orderedDocs[i]["_id"]),
                Builders<BsonDocument>.Update
                    .Set("BotUserId", botUserId)
                    .Unset("BotId")
                    .Set("Order", i)
                    .Set("UpdatedAt", DateTime.UtcNow));
        }
    }

    private IMongoCollection<BsonDocument> GetCollection()
        => mongoDatabase.GetCollection<BsonDocument>(CollectionName);

    private async Task<IMessageMedia> SaveAndValidatePreviewMediaAsync(IRequestInput input, IInputMedia? inputMedia)
    {
        if (inputMedia is not (TInputMediaUploadedPhoto or TInputMediaPhoto or TInputMediaUploadedDocument or TInputMediaDocument))
        {
            RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();
            return null!;
        }

        var savedMedia = await mediaHelper.SaveMediaAsync(inputMedia, input.UserId);
        if (savedMedia is TMessageMediaPhoto { Photo: TPhoto } or TMessageMediaDocument { Document: TDocument })
        {
            return savedMedia;
        }

        RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();
        return null!;
    }

    private static (string MediaType, long MediaId, long AccessHash) ExtractSavedMediaInfo(IMessageMedia media)
    {
        return media switch
        {
            TMessageMediaPhoto { Photo: TPhoto photo } => ("photo", photo.Id, photo.AccessHash),
            TMessageMediaDocument { Document: TDocument doc } => ("document", doc.Id, doc.AccessHash),
            _ => throw new RpcException(RpcErrors.RpcErrors400.MediaInvalid)
        };
    }

    private static (string MediaType, long MediaId) ExtractInputMediaIdentifier(IInputMedia? media)
    {
        return media switch
        {
            TInputMediaPhoto { Id: TInputPhoto p } => ("photo", p.Id),
            TInputMediaDocument { Id: TInputDocument d } => ("document", d.Id),
            _ => throw new RpcException(RpcErrors.RpcErrors400.MediaInvalid)
        };
    }

    private static BsonDocument BuildDocument(
        long botUserId,
        string langCode,
        string mediaType,
        long mediaId,
        long accessHash,
        IMessageMedia savedMedia,
        int order,
        int date)
    {
        var doc = new BsonDocument
        {
            ["_id"] = $"bot-preview-media-{botUserId}-{date}-{Guid.NewGuid():N}",
            ["BotUserId"] = botUserId,
            ["LangCode"] = langCode,
            ["MediaType"] = mediaType,
            ["MediaId"] = mediaId,
            ["AccessHash"] = accessHash,
            ["MediaBytes"] = new BsonBinaryData(savedMedia.ToBytes()),
            ["Order"] = order,
            ["Date"] = date,
            ["UpdatedAt"] = DateTime.UtcNow
        };

        if (mediaType == "photo")
        {
            doc["PhotoId"] = mediaId;
        }
        else
        {
            doc["DocumentId"] = mediaId;
        }

        return doc;
    }

    private static FilterDefinition<BsonDocument> BuildBotFilter(long botUserId)
    {
        return Builders<BsonDocument>.Filter.Or(
            Builders<BsonDocument>.Filter.Eq("BotUserId", botUserId),
            Builders<BsonDocument>.Filter.Eq("BotId", botUserId));
    }

    private static async Task<List<BsonDocument>> FindByBotAndLangAsync(
        IMongoCollection<BsonDocument> collection,
        long botUserId,
        string normalizedLang)
    {
        var filter = string.IsNullOrEmpty(normalizedLang)
            ? Builders<BsonDocument>.Filter.And(
                BuildBotFilter(botUserId),
                Builders<BsonDocument>.Filter.Or(
                    Builders<BsonDocument>.Filter.Eq("LangCode", ""),
                    Builders<BsonDocument>.Filter.Eq("LangCode", BsonNull.Value),
                    Builders<BsonDocument>.Filter.Exists("LangCode", false)))
            : Builders<BsonDocument>.Filter.And(
                BuildBotFilter(botUserId),
                Builders<BsonDocument>.Filter.Eq("LangCode", normalizedLang));

        return await collection.Find(filter).ToListAsync();
    }

    private static BsonDocument? FindMatchingDoc(List<BsonDocument> docs, string mediaType, long mediaId)
    {
        foreach (var doc in docs)
        {
            var docMediaId = TryGetInt64(doc, "MediaId")
                ?? (mediaType == "photo" ? TryGetInt64(doc, "PhotoId") : TryGetInt64(doc, "DocumentId"));
            if (docMediaId == mediaId)
            {
                if (!doc.TryGetValue("MediaType", out var mt) || !mt.IsString ||
                    string.Equals(mt.AsString, mediaType, StringComparison.OrdinalIgnoreCase))
                {
                    return doc;
                }
            }
        }

        return null;
    }

    private TVector<IBotPreviewMedia> ToPreviewVector(List<BsonDocument> docs)
    {
        var sorted = SortDocs(docs);
        var result = new TVector<IBotPreviewMedia>();

        foreach (var doc in sorted)
        {
            var media = DeserializeMedia(doc);
            if (media == null || media is TMessageMediaEmpty)
            {
                continue;
            }

            result.Add(new TBotPreviewMedia
            {
                Date = GetDate(doc),
                Media = RefreshFileReference(media)
            });
        }

        return result;
    }

    private IMessageMedia? DeserializeMedia(BsonDocument doc)
    {
        if (doc.TryGetValue("MediaBytes", out var bytesVal) &&
            bytesVal.BsonType == BsonType.Binary &&
            bytesVal.AsByteArray.Length > 0)
        {
            var buffer = new ReadOnlyMemory<byte>(bytesVal.AsByteArray);
            var media = buffer.Read<IMessageMedia>();
            if (media is not TMessageMediaEmpty)
            {
                return media;
            }
        }

        // Legacy fallback: rows inserted before MediaBytes was persisted.
        if (!doc.TryGetValue("MediaType", out var mtVal) || !mtVal.IsString)
        {
            return null;
        }

        var date = GetDate(doc);
        var dcId = (int)(TryGetInt64(doc, "DcId") ?? 2);
        var accessHash = TryGetInt64(doc, "AccessHash") ?? 0;

        return mtVal.AsString switch
        {
            "photo" when (TryGetInt64(doc, "PhotoId") ?? TryGetInt64(doc, "MediaId")) is { } photoId => new TMessageMediaPhoto
            {
                Photo = new TPhoto
                {
                    Id = photoId,
                    AccessHash = accessHash,
                    FileReference = fileReferenceHelper.Create(AccessHashType.Photo, photoId),
                    Date = date,
                    Sizes = new TVector<IPhotoSize>(),
                    DcId = dcId
                }
            },
            "document" when (TryGetInt64(doc, "DocumentId") ?? TryGetInt64(doc, "MediaId")) is { } documentId => new TMessageMediaDocument
            {
                Document = new TDocument
                {
                    Id = documentId,
                    AccessHash = accessHash,
                    FileReference = fileReferenceHelper.Create(AccessHashType.Document, documentId),
                    Date = date,
                    MimeType = doc.TryGetValue("MimeType", out var mime) && mime.IsString ? mime.AsString : "video/mp4",
                    Size = TryGetInt64(doc, "Size") ?? 0,
                    Thumbs = new TVector<IPhotoSize>(),
                    VideoThumbs = new TVector<IVideoSize>(),
                    DcId = dcId,
                    Attributes = new TVector<IDocumentAttribute>()
                }
            },
            _ => null
        };
    }

    private IMessageMedia RefreshFileReference(IMessageMedia media)
    {
        switch (media)
        {
            case TMessageMediaPhoto { Photo: TPhoto photo }:
                photo.FileReference = fileReferenceHelper.Create(AccessHashType.Photo, photo.Id);
                photo.Sizes ??= new TVector<IPhotoSize>();
                break;
            case TMessageMediaDocument { Document: TDocument doc }:
                doc.FileReference = fileReferenceHelper.Create(AccessHashType.Document, doc.Id);
                doc.Thumbs ??= new TVector<IPhotoSize>();
                doc.VideoThumbs ??= new TVector<IVideoSize>();
                doc.Attributes ??= new TVector<IDocumentAttribute>();
                break;
        }

        return media;
    }

    private static List<BsonDocument> SortDocs(List<BsonDocument> docs)
    {
        return docs
            .OrderBy(d => GetOrder(d, int.MaxValue))
            .ThenBy(GetDate)
            .ToList();
    }

    private static int GetOrder(BsonDocument doc, int defaultValue)
    {
        return TryGetInt64(doc, "Order") is { } order ? (int)order : defaultValue;
    }

    private static int GetDate(BsonDocument doc)
    {
        if (TryGetInt64(doc, "Date") is { } date)
        {
            return (int)date;
        }

        if (doc.TryGetValue("CreatedAt", out var createdAt) && createdAt.IsValidDateTime)
        {
            return (int)new DateTimeOffset(createdAt.ToUniversalTime()).ToUnixTimeSeconds();
        }

        return 0;
    }

    private static string GetLangCode(BsonDocument doc)
    {
        return doc.TryGetValue("LangCode", out var lang) && lang.IsString
            ? lang.AsString.Trim().ToLowerInvariant()
            : string.Empty;
    }

    private static string NormalizeLangCode(string? langCode)
    {
        if (string.IsNullOrWhiteSpace(langCode))
        {
            return string.Empty;
        }

        var normalized = langCode.Trim().ToLowerInvariant();
        if (normalized.Length > 10)
        {
            RpcErrors.RpcErrors400.LangCodeInvalid.ThrowRpcError();
        }

        return normalized;
    }

    private static List<string> BuildLanguageFallbackChain(string? preferredLangCode)
    {
        var chain = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(preferredLangCode))
        {
            var normalized = preferredLangCode.Trim().ToLowerInvariant();
            chain.Add(normalized);
            var dashIdx = normalized.IndexOfAny(['-', '_']);
            if (dashIdx > 0)
            {
                var baseLang = normalized[..dashIdx];
                if (!chain.Contains(baseLang, StringComparer.OrdinalIgnoreCase))
                {
                    chain.Add(baseLang);
                }
            }
        }

        chain.Add(string.Empty);
        return chain;
    }

    private static long? TryGetInt64(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var value) || value.IsBsonNull)
        {
            return null;
        }

        return value.BsonType switch
        {
            BsonType.Int64 => value.AsInt64,
            BsonType.Int32 => value.AsInt32,
            BsonType.Double => (long)value.AsDouble,
            _ => null
        };
    }
}
