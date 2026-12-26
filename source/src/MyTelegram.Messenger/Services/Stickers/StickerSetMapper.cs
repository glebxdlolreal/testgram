using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Stickers;

/// <inheritdoc />
public class StickerSetMapper(
    IMongoDatabase mongoDatabase,
    IStickerSetStore stickerSetStore,
    IInstalledStickerSetStore installedStickerSetStore,
    IAccessHashHelper2 accessHashHelper,
    IFileReferenceHelper fileReferenceHelper) : IStickerSetMapper, ITransientDependency
{
    public const string DocumentCollectionName = "eventflow-documentreadmodel";

    private IMongoCollection<BsonDocument> Documents =>
        mongoDatabase.GetCollection<BsonDocument>(DocumentCollectionName);

    public Schema.TStickerSet BuildHeader(IRequestInput input, BsonDocument stickerSetDocument,
        InstalledStickerSetDocument? installed)
    {
        var setId = stickerSetDocument.GetInt64("StickerSetId");
        var documentIds = stickerSetDocument.GetInt64List("DocumentIds");
        var thumbs = StickerSetPackReader.ReadThumbs(stickerSetDocument);
        var thumbDocumentId = stickerSetDocument.GetInt64("ThumbDocumentId");

        return new Schema.TStickerSet
        {
            Id = setId,
            AccessHash = accessHashHelper.GenerateAccessHash(input.UserId, input.AccessHashKeyId, setId,
                AccessHashType.StickerSet),
            Title = stickerSetDocument.GetString("Title"),
            ShortName = StickerSetPackReader.ReadShortName(stickerSetDocument),
            Count = stickerSetDocument.GetInt32("Count", documentIds.Count),
            Hash = StickerSetHashHelper.ComputeHash(stickerSetDocument),
            Masks = stickerSetDocument.GetBool("Masks"),
            Emojis = stickerSetDocument.GetBool("Emojis"),
            TextColor = stickerSetDocument.GetBool("TextColor"),
            ChannelEmojiStatus = stickerSetDocument.GetBool("ChannelEmojiStatus"),
            Official = stickerSetDocument.GetBool("Official"),
            // creator is per-user: it gates the "edit this pack" UI, so it must reflect who is asking.
            Creator = stickerSetDocument.GetInt64("CreatorUserId") == input.UserId,
            Archived = installed?.Archived ?? false,
            // installed_date doubles as the "is it installed" flag — the thumbs/thumb_version group and
            // this one are the only optional fields clients branch on structurally.
            InstalledDate = installed?.Date,
            Thumbs = thumbs.Count > 0 ? thumbs : null,
            ThumbDcId = thumbs.Count > 0 ? stickerSetDocument.GetInt32("ThumbDcId", MyTelegramConsts.MediaDcId) : null,
            ThumbVersion = thumbs.Count > 0 ? stickerSetDocument.GetInt32("ThumbVersion") : null,
            ThumbDocumentId = thumbDocumentId != 0 ? thumbDocumentId : null
        };
    }

    public async Task<Schema.Messages.TStickerSet> BuildFullAsync(IRequestInput input,
        BsonDocument stickerSetDocument, string? diceEmoticon = null,
        CancellationToken cancellationToken = default)
    {
        var documentIds = stickerSetDocument.GetInt64List("DocumentIds");
        var documents = await BuildSetDocumentsAsync(input, stickerSetDocument, documentIds, diceEmoticon,
            cancellationToken);

        var installed = await GetInstalledAsync(input.UserId, stickerSetDocument.GetInt64("StickerSetId"),
            cancellationToken);

        var (packs, keywords) = BuildIndexes(stickerSetDocument, documents, diceEmoticon);
        return new Schema.Messages.TStickerSet
        {
            Set = BuildHeader(input, stickerSetDocument, installed),
            Packs = packs,
            Keywords = keywords,
            Documents = new TVector<IDocument>(documents)
        };
    }

    public async Task<Schema.Messages.TStickerSet?> BuildFullByIdAsync(IRequestInput input, long stickerSetId,
        CancellationToken cancellationToken = default)
    {
        var stickerSetDocument = await stickerSetStore.FindByIdAsync(stickerSetId, cancellationToken);

        return stickerSetDocument == null
            ? null
            : await BuildFullAsync(input, stickerSetDocument, cancellationToken: cancellationToken);
    }

    public async Task<List<IStickerSetCovered>> BuildCoveredAsync(IRequestInput input,
        IReadOnlyList<BsonDocument> stickerSetDocuments, bool full,
        CancellationToken cancellationToken = default)
    {
        if (stickerSetDocuments.Count == 0)
        {
            return [];
        }

        var setIds = stickerSetDocuments.Select(p => p.GetInt64("StickerSetId")).ToList();
        var overlay = await installedStickerSetStore.GetOverlayAsync(input.UserId, setIds, cancellationToken);

        var groups = stickerSetDocuments.Select(set => set.GetInt64List("DocumentIds")).ToList();
        var documentRows = full
            ? await LoadDocumentRowsAsync(groups.SelectMany(ids => ids).ToList(), cancellationToken)
            : await LoadPreviewRowsAsync(groups, 1, cancellationToken);

        var result = new List<IStickerSetCovered>(stickerSetDocuments.Count);
        foreach (var (setDocument, ids) in stickerSetDocuments.Zip(groups))
        {
            var setId = setDocument.GetInt64("StickerSetId");
            var header = BuildHeader(input, setDocument, overlay.GetValueOrDefault(setId));
            var documentIds = full ? ids : ids.Where(documentRows.ContainsKey).Take(1).ToList();
            var documents = BuildDocuments(input, setDocument, documentIds, documentRows, null);

            if (full)
            {
                var (packs, keywords) = BuildIndexes(setDocument, documents);
                result.Add(new TStickerSetFullCovered
                {
                    Set = header,
                    Packs = packs,
                    Keywords = keywords,
                    Documents = new TVector<IDocument>(documents)
                });

                continue;
            }

            // stickerSetCovered.cover is not optional, so a set whose documents are all missing still has
            // to carry something; documentEmpty is what the official server sends and clients skip it.
            result.Add(new TStickerSetCovered
            {
                Set = header,
                Cover = documents.Count > 0 ? documents[0] : new TDocumentEmpty { Id = 0 }
            });
        }

        return result;
    }

    private static (TVector<IStickerPack>, TVector<IStickerKeyword>) BuildIndexes(BsonDocument set,
        IReadOnlyList<IDocument> documents, string? diceEmoticon = null)
    {
        var ids = documents.Select(document => document.Id).ToHashSet();
        var packs = StickerSetPackReader.ReadPacks(set, diceEmoticon);
        foreach (var pack in packs)
        {
            if (pack.Documents.Any(id => !ids.Contains(id)))
            {
                pack.Documents = new TVector<long>(pack.Documents.Where(ids.Contains));
            }
        }

        var keywords = StickerSetPackReader.ReadKeywords(set);
        return (new TVector<IStickerPack>(packs.Where(pack => pack.Documents.Count > 0)),
            new TVector<IStickerKeyword>(keywords.Where(keyword => ids.Contains(keyword.DocumentId))));
    }

    private async Task<Dictionary<long, BsonDocument>> LoadPreviewRowsAsync(IReadOnlyList<List<long>> groups,
        int limit, CancellationToken cancellationToken)
    {
        var firstIds = groups.SelectMany(ids => ids.Take(limit)).Distinct().ToList();
        var rows = await LoadDocumentRowsAsync(firstIds, cancellationToken);
        if (rows.Count < firstIds.Count)
        {
            var fallbackIds = groups.Where(ids => ids.Take(limit).Any(id => !rows.ContainsKey(id)))
                .SelectMany(ids => ids.Skip(limit)).Where(id => !rows.ContainsKey(id)).Distinct().ToList();
            foreach (var (id, row) in await LoadDocumentRowsAsync(fallbackIds, cancellationToken))
            {
                rows[id] = row;
            }
        }

        return rows;
    }

    public async Task<List<IDocument>> BuildDocumentsAsync(IRequestInput input, IReadOnlyList<long> documentIds,
        CancellationToken cancellationToken = default)
    {
        if (documentIds.Count == 0)
        {
            return [];
        }

        var rows = await LoadDocumentRowsAsync(documentIds, cancellationToken);
        var result = new List<IDocument>(documentIds.Count);

        foreach (var documentId in documentIds)
        {
            if (rows.TryGetValue(documentId, out var row))
            {
                var document = BuildDocument(input, row, null, null, false, false);
                if (GetStickerReference(document).Set is { Id: not 0 } set)
                {
                    set.AccessHash = accessHashHelper.GenerateAccessHash(input.UserId, input.AccessHashKeyId,
                        set.Id, AccessHashType.StickerSet);
                }

                result.Add(document);
            }
        }

        return result;
    }

    public async Task<List<IStickerPack>> BuildPacksForDocumentsAsync(IReadOnlyList<IDocument> documents,
        CancellationToken cancellationToken = default)
    {
        var references = documents.OfType<TDocument>().DistinctBy(p => p.Id)
            .Select(document => (document.Id, Reference: GetStickerReference(document)))
            .ToList();
        var ids = references.Select(p => p.Reference.Set?.Id ?? 0).Where(id => id != 0).Distinct().ToList();
        var sets = await stickerSetStore.FindManyAsync(ids, cancellationToken);
        var indexes = sets.ToDictionary(p => p.Key, p => StickerSetPackReader.ReadEmojisByDocument(p.Value));
        var emojis = new Dictionary<long, List<string>>();
        foreach (var (id, reference) in references)
        {
            emojis[id] = reference.Set != null && indexes.TryGetValue(reference.Set.Id, out var index) &&
                         index.TryGetValue(id, out var list)
                ? list
                : StickerSetPackReader.SplitEmojis(reference.Alt);
        }

        return StickerSetPackReader.GroupByEmoji(references.Select(p => p.Id), emojis);
    }

    private static (TInputStickerSetID? Set, string? Alt) GetStickerReference(TDocument document)
    {
        foreach (var attribute in document.Attributes)
        {
            switch (attribute)
            {
                case TDocumentAttributeSticker sticker:
                    return (sticker.Stickerset as TInputStickerSetID, sticker.Alt);
                case TDocumentAttributeCustomEmoji emoji:
                    return (emoji.Stickerset as TInputStickerSetID, emoji.Alt);
            }
        }

        return default;
    }

    public async Task<List<IDocument>> BuildPreviewDocumentsAsync(BsonDocument stickerSetDocument, int maxCount = 4,
        CancellationToken cancellationToken = default)
    {
        var limit = Math.Clamp(maxCount, 1, 10);
        var ids = stickerSetDocument.GetInt64List("DocumentIds");
        var rows = await LoadPreviewRowsAsync([ids], limit, cancellationToken);
        var documentIds = ids.Where(rows.ContainsKey).Take(limit).ToList();
        var isEmojiSet = stickerSetDocument.GetBool("Emojis");
        var textColor = stickerSetDocument.GetBool("TextColor");
        var isMaskSet = stickerSetDocument.GetBool("Masks");
        var altByDocumentId = StickerSetPackReader.BuildAltByDocumentId(stickerSetDocument, null);
        var setId = stickerSetDocument.GetInt64("StickerSetId");
        var setAccessHash = stickerSetDocument.GetInt64("AccessHash");
        var inputSet = setId == 0 ? null : new TInputStickerSetID { Id = setId, AccessHash = setAccessHash };

        var result = new List<IDocument>(documentIds.Count);
        foreach (var documentId in documentIds)
        {
            var row = rows[documentId];
            result.Add(new TDocument
            {
                Id = documentId,
                AccessHash = row.GetInt64("AccessHash"),
                FileReference = fileReferenceHelper.Create(AccessHashType.Document, documentId),
                Date = row.GetInt32("Date"),
                MimeType = row.GetString("MimeType", "application/octet-stream"),
                Size = row.GetInt64("Size"),
                DcId = row.GetInt32("DcId") > 0 ? row.GetInt32("DcId") : MyTelegramConsts.MediaDcId,
                Thumbs = StickerSetPackReader.ReadThumbs(row),
                VideoThumbs = StickerSetPackReader.ReadVideoThumbs(row),
                Attributes = BuildAttributes(row, inputSet, altByDocumentId.GetValueOrDefault(documentId),
                    isEmojiSet, textColor, isMaskSet)
            });
        }

        return result;
    }

    private async Task<InstalledStickerSetDocument?> GetInstalledAsync(long userId, long stickerSetId,
        CancellationToken cancellationToken)
    {
        var overlay = await installedStickerSetStore.GetOverlayAsync(userId, [stickerSetId], cancellationToken);

        return overlay.GetValueOrDefault(stickerSetId);
    }

    private async Task<Dictionary<long, BsonDocument>> LoadDocumentRowsAsync(IReadOnlyCollection<long> documentIds,
        CancellationToken cancellationToken)
    {
        if (documentIds.Count == 0)
        {
            return [];
        }

        var rows = await Documents
            .Find(Builders<BsonDocument>.Filter.In("DocumentId",
                documentIds.Distinct().Select(p => (BsonValue)new BsonInt64(p))))
            .ToListAsync(cancellationToken);

        var result = new Dictionary<long, BsonDocument>(rows.Count);
        foreach (var row in rows)
        {
            result[row.GetInt64("DocumentId")] = row;
        }

        return result;
    }

    private async Task<List<IDocument>> BuildSetDocumentsAsync(IRequestInput input, BsonDocument stickerSetDocument,
        IReadOnlyList<long> documentIds, string? diceEmoticon, CancellationToken cancellationToken)
    {
        var rows = await LoadDocumentRowsAsync(documentIds, cancellationToken);

        return BuildDocuments(input, stickerSetDocument, documentIds, rows, diceEmoticon);
    }

    private List<IDocument> BuildDocuments(IRequestInput input, BsonDocument? stickerSetDocument,
        IReadOnlyList<long> documentIds, Dictionary<long, BsonDocument> rows, string? diceEmoticon)
    {
        var isEmojiSet = stickerSetDocument?.GetBool("Emojis") ?? false;
        var textColor = stickerSetDocument?.GetBool("TextColor") ?? false;
        var isMaskSet = stickerSetDocument?.GetBool("Masks") ?? false;
        var altByDocumentId = stickerSetDocument == null
            ? []
            : StickerSetPackReader.BuildAltByDocumentId(stickerSetDocument, diceEmoticon);

        var setId = stickerSetDocument?.GetInt64("StickerSetId") ?? 0;
        var setAccessHash = setId == 0
            ? 0
            : accessHashHelper.GenerateAccessHash(input.UserId, input.AccessHashKeyId, setId,
                AccessHashType.StickerSet);

        var result = new List<IDocument>(documentIds.Count);
        foreach (var documentId in documentIds)
        {
            if (!rows.TryGetValue(documentId, out var row))
            {
                // A set that references a document nobody stored: dropping it is the only safe option,
                // because a document the client cannot download shows as a permanently blank tile.
                continue;
            }

            result.Add(BuildDocument(input, row,
                stickerSetDocument == null ? null : new TInputStickerSetID { Id = setId, AccessHash = setAccessHash },
                altByDocumentId.GetValueOrDefault(documentId), isEmojiSet, textColor, isMaskSet));
        }

        return result;
    }

    private TDocument BuildDocument(IRequestInput input, BsonDocument row, TInputStickerSetID? stickerset,
        string? altFromPack, bool isEmojiSet, bool textColor, bool isMaskSet = false)
    {
        var documentId = row.GetInt64("DocumentId");

        return new TDocument
        {
            Id = documentId,
            // Per-session, like every other media reference on this server; see AccessHashHelper2.
            AccessHash = accessHashHelper.GenerateAccessHash(input.UserId, input.AccessHashKeyId, documentId,
                AccessHashType.Document),
            FileReference = fileReferenceHelper.Create(AccessHashType.Document, documentId),
            Date = row.GetInt32("Date"),
            MimeType = row.GetString("MimeType", "application/octet-stream"),
            Size = row.GetInt64("Size"),
            // dc_id = 0 points the client at a datacenter that does not exist and makes it spam
            // help.getConfig instead of downloading.
            DcId = row.GetInt32("DcId") > 0 ? row.GetInt32("DcId") : MyTelegramConsts.MediaDcId,
            Thumbs = StickerSetPackReader.ReadThumbs(row),
            VideoThumbs = StickerSetPackReader.ReadVideoThumbs(row),
            Attributes = BuildAttributes(row, stickerset, altFromPack, isEmojiSet, textColor, isMaskSet)
        };
    }

    /// <summary>
    /// The stored attributes, with the sticker classification reconciled against the set the document is
    /// being returned as part of.
    ///
    /// <para>Both halves matter. A custom-emoji set whose documents carry only
    /// <c>documentAttributeSticker</c> renders as plain stickers, and a sticker set whose documents carry
    /// <c>documentAttributeCustomEmoji</c> is rejected outright. And the <c>stickerset</c> field has to
    /// name <i>this</i> set with the caller's own access hash, or long-pressing a sticker cannot open the
    /// pack it came from.</para>
    /// </summary>
    private static TVector<IDocumentAttribute> BuildAttributes(BsonDocument row, TInputStickerSetID? stickerset,
        string? altFromPack, bool isEmojiSet, bool textColor, bool isMaskSet)
    {
        var stored = StickerAttributeSerializer.Read(row);

        if (stickerset == null)
        {
            return stored.Count > 0 ? new TVector<IDocumentAttribute>(stored) : [];
        }

        var attributes = stored
            .Where(p => isEmojiSet ? p is not TDocumentAttributeSticker : p is not TDocumentAttributeCustomEmoji)
            .ToList();

        var hasPrimary = isEmojiSet
            ? attributes.Any(p => p is TDocumentAttributeCustomEmoji)
            : attributes.Any(p => p is TDocumentAttributeSticker);

        if (!hasPrimary)
        {
            attributes.Insert(0, isEmojiSet
                ? new TDocumentAttributeCustomEmoji
                {
                    Alt = altFromPack ?? string.Empty,
                    Stickerset = stickerset,
                    Free = true,
                    TextColor = textColor
                }
                : new TDocumentAttributeSticker
                {
                    Alt = altFromPack ?? string.Empty,
                    Stickerset = stickerset,
                    Mask = isMaskSet
                });

            return new TVector<IDocumentAttribute>(attributes);
        }

        foreach (var attribute in attributes)
        {
            switch (attribute)
            {
                case TDocumentAttributeCustomEmoji customEmoji:
                    customEmoji.Alt = PreferStoredAlt(customEmoji.Alt, altFromPack);
                    customEmoji.Stickerset = stickerset;
                    customEmoji.TextColor = textColor;
                    break;
                case TDocumentAttributeSticker sticker:
                    sticker.Alt = PreferStoredAlt(sticker.Alt, altFromPack);
                    sticker.Stickerset = stickerset;
                    // mask_coords stays as stored: it is per-sticker, not per-set.
                    sticker.Mask = isMaskSet;
                    break;
            }
        }

        return new TVector<IDocumentAttribute>(attributes);
    }

    /// <summary>
    /// The alt recorded on the document wins over the one derived from the pack it belongs to.
    ///
    /// <para>Telegram's own <c>stickerPack.emoticon</c> carries no U+FE0F variation selector while the
    /// documents' <c>alt</c> does, for 207 of the seeded documents. Deriving alt from the pack therefore
    /// silently stripped it — harmless on Android, which strips FE0F on both sides of the comparison in
    /// <c>MediaDataController.getEmojiAnimatedSticker</c>, but tdlib-based clients (iOS, Desktop, tdweb)
    /// compare the raw string and then fail to find the emoji they asked for.</para>
    /// </summary>
    private static string PreferStoredAlt(string? storedAlt, string? altFromPack)
    {
        return string.IsNullOrEmpty(storedAlt) ? altFromPack ?? string.Empty : storedAlt;
    }
}
