using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Stickers;

/// <inheritdoc />
public class StickerSetEditor(
    IMongoDatabase mongoDatabase,
    IStickerSetStore stickerSetStore,
    IStickerDocumentValidator documentValidator,
    IAppConfigHelper appConfigHelper) : IStickerSetEditor, ITransientDependency
{
    /// <summary>
    /// <a href="https://corefork.telegram.org/api/config#stickers-in-set-limit">how many stickers one set
    /// may hold</a>. Telegram does not publish it in appConfig, so the documented ceiling is the default.
    /// </summary>
    private const int StickersInSetLimitFallback = 120;

    private IMongoCollection<BsonDocument> Documents =>
        mongoDatabase.GetCollection<BsonDocument>(StickerSetMapper.DocumentCollectionName);

    public async Task<BsonDocument> CreateAsync(long ownerUserId, long stickerSetId, string title,
        string shortName, bool masks, bool emojis, bool textColor,
        IReadOnlyList<TInputStickerSetItem> stickers, long? thumbDocumentId,
        CancellationToken cancellationToken = default)
    {
        if (stickers.Count == 0)
        {
            RpcErrors.RpcErrors400.StickersEmpty.ThrowRpcError();
        }

        if (stickers.Count > StickersInSetLimit)
        {
            RpcErrors.RpcErrors400.StickerpackStickersTooMuch.ThrowRpcError();
        }

        var setDocument = new BsonDocument
        {
            ["_id"] = $"stickersetreadmodel-{stickerSetId}",
            ["Id"] = $"stickersetreadmodel-{stickerSetId}",
            ["StickerSetId"] = stickerSetId,
            // The access hash a client sees is derived per session by AccessHashHelper2; this stored value
            // exists only so rows written here look like the seeded ones.
            ["AccessHash"] = stickerSetId,
            ["ShortName"] = shortName,
            ["Slug"] = shortName,
            ["Title"] = title,
            ["Count"] = 0,
            ["DocumentIds"] = new BsonArray(),
            ["Packs"] = new BsonArray(),
            ["Keywords"] = new BsonArray(),
            ["Masks"] = masks,
            ["Emojis"] = emojis,
            ["TextColor"] = textColor,
            ["Official"] = false,
            ["CreatorUserId"] = ownerUserId,
            ["Date"] = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["Version"] = 0L
        };

        await ApplyAsync(setDocument, stickers, null, cancellationToken);

        if (thumbDocumentId is not null and not 0)
        {
            setDocument["ThumbDocumentId"] = thumbDocumentId.Value;
        }

        Touch(setDocument);
        await stickerSetStore.InsertAsync(setDocument, cancellationToken);

        return setDocument;
    }

    private int StickersInSetLimit =>
        appConfigHelper.GetInt32Value("stickers_in_set_limit", StickersInSetLimitFallback);

    public async Task AddAsync(BsonDocument stickerSetDocument, TInputStickerSetItem sticker,
        CancellationToken cancellationToken = default)
    {
        if (stickerSetDocument.GetInt64List("DocumentIds").Count >= StickersInSetLimit)
        {
            RpcErrors.RpcErrors400.StickerpackStickersTooMuch.ThrowRpcError();
        }

        await ApplyAsync(stickerSetDocument, [sticker], null, cancellationToken);
        await SaveAsync(stickerSetDocument, cancellationToken);
    }

    public async Task RemoveAsync(BsonDocument stickerSetDocument, long documentId,
        CancellationToken cancellationToken = default)
    {
        var documentIds = stickerSetDocument.GetInt64List("DocumentIds");
        if (!documentIds.Remove(documentId))
        {
            RpcErrors.RpcErrors400.StickerInvalid.ThrowRpcError();
        }

        var emojisByDocument = StickerSetPackReader.ReadEmojisByDocument(stickerSetDocument);
        var keywordsByDocument = ReadKeywordsByDocument(stickerSetDocument);
        if (stickerSetDocument.GetBool("Emojis") && stickerSetDocument.GetInt64("ThumbDocumentId") == documentId)
        {
            stickerSetDocument.Remove("ThumbDocumentId");
        }

        emojisByDocument.Remove(documentId);
        keywordsByDocument.Remove(documentId);

        Rebuild(stickerSetDocument, documentIds, emojisByDocument, keywordsByDocument);
        await SaveAsync(stickerSetDocument, cancellationToken);
    }

    public async Task MoveAsync(BsonDocument stickerSetDocument, long documentId, int position,
        CancellationToken cancellationToken = default)
    {
        var documentIds = stickerSetDocument.GetInt64List("DocumentIds");
        if (!documentIds.Remove(documentId))
        {
            RpcErrors.RpcErrors400.StickerInvalid.ThrowRpcError();
        }

        documentIds.Insert(Math.Clamp(position, 0, documentIds.Count), documentId);

        Rebuild(stickerSetDocument, documentIds, StickerSetPackReader.ReadEmojisByDocument(stickerSetDocument),
            ReadKeywordsByDocument(stickerSetDocument));
        await SaveAsync(stickerSetDocument, cancellationToken);
    }

    public async Task ReplaceAsync(BsonDocument stickerSetDocument, long oldDocumentId,
        TInputStickerSetItem newSticker, CancellationToken cancellationToken = default)
    {
        await ApplyAsync(stickerSetDocument, [newSticker], oldDocumentId, cancellationToken);
        await SaveAsync(stickerSetDocument, cancellationToken);
    }

    public async Task ChangeAsync(BsonDocument stickerSetDocument, long documentId, string? emoji,
        IMaskCoords? maskCoords, string? keywords, CancellationToken cancellationToken = default)
    {
        var documentIds = stickerSetDocument.GetInt64List("DocumentIds");
        if (!documentIds.Contains(documentId))
        {
            RpcErrors.RpcErrors400.StickerInvalid.ThrowRpcError();
        }

        var emojisByDocument = StickerSetPackReader.ReadEmojisByDocument(stickerSetDocument);
        var keywordsByDocument = ReadKeywordsByDocument(stickerSetDocument);

        if (stickerSetDocument.GetBool("Masks") ? !string.IsNullOrEmpty(keywords) : maskCoords != null)
        {
            RpcErrors.RpcErrors400.StickerInvalid.ThrowRpcError();
        }

        if (!string.IsNullOrEmpty(emoji))
        {
            var tags = StickerSetPackReader.SplitEmojis(emoji);
            if (tags.Count == 0)
            {
                RpcErrors.RpcErrors400.StickerInvalid.ThrowRpcError();
            }

            emojisByDocument[documentId] = tags;
        }

        if (keywords != null)
        {
            var parsed = ParseKeywords(keywords);
            if (parsed.Count > 0)
            {
                keywordsByDocument[documentId] = parsed;
            }
            else
            {
                keywordsByDocument.Remove(documentId);
            }
        }

        Rebuild(stickerSetDocument, documentIds, emojisByDocument, keywordsByDocument);

        // The emoji and the mask coordinates live on the document too, because that is where every reader
        // outside a stickerset response takes them from.
        if (!string.IsNullOrEmpty(emoji) || maskCoords != null)
        {
            var alt = string.IsNullOrEmpty(emoji) ? null : emojisByDocument[documentId].FirstOrDefault();
            var row = await Documents.Find(Builders<BsonDocument>.Filter.Eq("DocumentId", documentId))
                .FirstOrDefaultAsync(cancellationToken);
            if (row == null)
            {
                RpcErrors.RpcErrors400.StickerInvalid.ThrowRpcError();
            }

            var update = BuildAttributeUpdate(stickerSetDocument, row!, alt, maskCoords, preserveOmitted: true);
            await Documents.UpdateOneAsync(update.Filter, update.Update, cancellationToken: cancellationToken);
        }

        await SaveAsync(stickerSetDocument, cancellationToken);
    }

    public async Task SetThumbAsync(BsonDocument stickerSetDocument, long? thumbDocumentId,
        CancellationToken cancellationToken = default)
    {
        if (thumbDocumentId is not null and not 0)
        {
            stickerSetDocument["ThumbDocumentId"] = thumbDocumentId.Value;
        }
        else
        {
            stickerSetDocument.Remove("ThumbDocumentId");
        }

        await SaveAsync(stickerSetDocument, cancellationToken);
    }

    private async Task ApplyAsync(BsonDocument set, IReadOnlyList<TInputStickerSetItem> stickers,
        long? replaceId, CancellationToken cancellationToken)
    {
        var ids = set.GetInt64List("DocumentIds");
        var emojis = StickerSetPackReader.ReadEmojisByDocument(set);
        var keywords = ReadKeywordsByDocument(set);
        var masks = set.GetBool("Masks");
        var inputs = stickers.Select(item => (Item: item, Id: (item.Document as TInputDocument)?.Id ?? 0)).ToList();
        if (inputs.Any(p => p.Id == 0 || (masks ? !string.IsNullOrEmpty(p.Item.Keywords) : p.Item.MaskCoords != null)))
        {
            RpcErrors.RpcErrors400.StickerInvalid.ThrowRpcError();
        }

        var rows = await Documents.Find(Builders<BsonDocument>.Filter.In("DocumentId", inputs.Select(p => p.Id)))
            .ToListAsync(cancellationToken);
        var byId = rows.ToDictionary(row => row.GetInt64("DocumentId"));
        var writes = new Dictionary<long, WriteModel<BsonDocument>>();

        foreach (var (item, id) in inputs)
        {
            if (!byId.TryGetValue(id, out var row) || !documentValidator.IsSticker(row, true))
            {
                var error = replaceId.HasValue
                    ? RpcErrors.RpcErrors400.StickerInvalid
                    : RpcErrors.RpcErrors400.StickerFileInvalid;
                error.ThrowRpcError();
            }

            var tags = StickerSetPackReader.SplitEmojis(item.Emoji);
            var words = ParseKeywords(item.Keywords);
            if (replaceId is long oldId)
            {
                var position = ids.IndexOf(oldId);
                if (position < 0 || (oldId != id && ids.Contains(id)))
                {
                    RpcErrors.RpcErrors400.StickerInvalid.ThrowRpcError();
                }

                ids[position] = id;
                if (tags.Count == 0)
                {
                    tags = emojis.GetValueOrDefault(oldId, []);
                }

                if (item.Keywords == null)
                {
                    words = keywords.GetValueOrDefault(oldId, []);
                }

                emojis.Remove(oldId);
                keywords.Remove(oldId);
                if (set.GetBool("Emojis") && set.GetInt64("ThumbDocumentId") == oldId)
                {
                    set["ThumbDocumentId"] = id;
                }
            }
            else
            {
                ids.Remove(id);
                ids.Add(id);
            }

            if (tags.Count == 0 && !masks)
            {
                RpcErrors.RpcErrors400.StickerEmojiInvalid.ThrowRpcError();
            }

            emojis[id] = tags;
            if (words.Count != 0)
            {
                keywords[id] = words;
            }
            else if (item.Keywords != null)
            {
                keywords.Remove(id);
            }

            writes[id] = BuildAttributeUpdate(set, row!, tags.FirstOrDefault(), item.MaskCoords,
                preserveOmitted: replaceId == id);
        }

        Rebuild(set, ids, emojis, keywords);
        await Documents.BulkWriteAsync(writes.Values, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Rewrites the four fields that describe the contents, keeping them consistent by construction.
    ///
    /// <para>Packs are grouped by emoji, not one per sticker: <c>stickerPack</c> is the set's emoji index,
    /// and clients build their own emoji-to-sticker map straight from it, so a pack per sticker means the
    /// same emoji appears repeatedly and only one of the stickers is ever found by it.</para>
    /// </summary>
    private static void Rebuild(BsonDocument stickerSetDocument, List<long> documentIds,
        Dictionary<long, List<string>> emojisByDocument, Dictionary<long, List<string>> keywordsByDocument)
    {
        stickerSetDocument["DocumentIds"] = new BsonArray(documentIds);
        stickerSetDocument["Count"] = documentIds.Count;

        var packs = StickerSetPackReader.GroupByEmoji(documentIds, emojisByDocument);
        stickerSetDocument["Packs"] = new BsonArray(packs.Select(p => new BsonDocument
        {
            ["Emoticon"] = p.Emoticon,
            ["Documents"] = new BsonArray(p.Documents)
        }));

        stickerSetDocument["Keywords"] = new BsonArray(documentIds
            .Where(keywordsByDocument.ContainsKey)
            .Select(p => new BsonDocument
            {
                ["DocumentId"] = p,
                ["Keyword"] = new BsonArray(keywordsByDocument[p])
            }));
    }

    private static Dictionary<long, List<string>> ReadKeywordsByDocument(BsonDocument stickerSetDocument)
    {
        var result = new Dictionary<long, List<string>>();
        if (!stickerSetDocument.TryGetValue("Keywords", out var value) || !value.IsBsonArray)
        {
            return result;
        }

        foreach (var item in value.AsBsonArray.Where(p => p.IsBsonDocument))
        {
            var keyword = item.AsBsonDocument;
            if (!keyword.TryGetValue("Keyword", out var words) || !words.IsBsonArray)
            {
                continue;
            }

            result[keyword.GetInt64("DocumentId")] =
                words.AsBsonArray.Where(p => p.IsString).Select(p => p.AsString).ToList();
        }

        return result;
    }

    /// <summary>
    /// <c>inputStickerSetItem.keywords</c> is one comma-separated string, the same form the Bot API takes.
    /// </summary>
    private static List<string> ParseKeywords(string? keywords)
    {
        if (string.IsNullOrWhiteSpace(keywords))
        {
            return [];
        }

        return keywords
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static UpdateOneModel<BsonDocument> BuildAttributeUpdate(BsonDocument stickerSetDocument,
        BsonDocument row, string? alt, IMaskCoords? maskCoords, bool preserveOmitted = false)
    {
        var existing = preserveOmitted ? StickerAttributeSerializer.Read(row) : [];
        var previousSticker = existing.OfType<TDocumentAttributeSticker>().FirstOrDefault();
        var previousEmoji = existing.OfType<TDocumentAttributeCustomEmoji>().FirstOrDefault();

        var setId = stickerSetDocument.GetInt64("StickerSetId");
        var stickerset = new TInputStickerSetID
        {
            Id = setId,
            AccessHash = stickerSetDocument.GetInt64("AccessHash")
        };

        var isEmojiSet = stickerSetDocument.GetBool("Emojis");
        IDocumentAttribute primary = isEmojiSet
            ? new TDocumentAttributeCustomEmoji
            {
                Alt = alt ?? previousEmoji?.Alt ?? string.Empty,
                Stickerset = stickerset,
                Free = previousEmoji?.Free ?? true,
                TextColor = stickerSetDocument.GetBool("TextColor")
            }
            : new TDocumentAttributeSticker
            {
                Alt = alt ?? previousSticker?.Alt ?? string.Empty,
                Stickerset = stickerset,
                Mask = stickerSetDocument.GetBool("Masks"),
                MaskCoords = maskCoords ?? previousSticker?.MaskCoords
            };

        return new UpdateOneModel<BsonDocument>(
            Builders<BsonDocument>.Filter.Eq("DocumentId", row.GetInt64("DocumentId")),
            Builders<BsonDocument>.Update.Set("Attributes2",
                StickerAttributeSerializer.WithPrimaryAttribute(row, primary)));
    }

    private Task SaveAsync(BsonDocument stickerSetDocument, CancellationToken cancellationToken)
    {
        Touch(stickerSetDocument);

        return stickerSetStore.ReplaceAsync(stickerSetDocument, cancellationToken);
    }

    /// <summary>
    /// Bumps the revision that feeds <see cref="StickerSetHashHelper"/>. Without it an edit that leaves the
    /// document ids and pack emoji alone — a new thumbnail, a keyword change — produces the same hash, and
    /// every client keeps the copy it already has.
    /// </summary>
    private static void Touch(BsonDocument stickerSetDocument)
    {
        stickerSetDocument["Version"] = stickerSetDocument.GetInt64("Version") + 1;
    }
}
