using MyTelegram.Messenger.Services.Stickers;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Fetch <a href="https://corefork.telegram.org/api/custom-emoji">custom emoji stickers »</a>.Returns a list of <a href="https://corefork.telegram.org/constructor/document">documents</a> with the animated custom emoji in TGS format, and a <a href="https://corefork.telegram.org/constructor/documentAttributeCustomEmoji">documentAttributeCustomEmoji</a> attribute with the original emoji and info about the emoji stickerset this custom emoji belongs to.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getCustomEmojiDocuments"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class GetCustomEmojiDocumentsHandler(
    IMongoDatabase mongoDatabase,
    IFileReferenceHelper fileReferenceHelper,
    IAccessHashHelper2 accessHashHelper) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetCustomEmojiDocuments, TVector<MyTelegram.Schema.IDocument>>
{
    /// <summary>
    /// How many ids one call may carry. tdlib marks the number as a server-side limit
    /// (<c>StickersManager.h</c>, <c>MAX_GET_CUSTOM_EMOJI_STICKERS = 200</c>) and splits larger
    /// requests itself (<c>get_custom_emoji_stickers_unlimited</c>), so no client sends more; the cap
    /// is here to keep the <c>$in</c> bounded rather than to reject anything real.
    /// </summary>
    private const int MaxDocumentIds = 200;

    protected override async Task<TVector<MyTelegram.Schema.IDocument>> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestGetCustomEmojiDocuments obj)
    {
        if (obj.DocumentId == null || obj.DocumentId.Count == 0)
        {
            return [];
        }

        // Duplicates and order both belong to the client: it matches the answer against its own
        // request, so a repeated id has to come back repeated and in place. Only the query is deduped.
        var requestedIds = obj.DocumentId.Take(MaxDocumentIds).ToList();
        var uniqueIds = requestedIds.Distinct().ToList();

        var docCol = mongoDatabase.GetCollection<BsonDocument>("eventflow-documentreadmodel");
        var filter = Builders<BsonDocument>.Filter.In("DocumentId", uniqueIds.Select(x => (BsonValue)new BsonInt64(x)));
        var docs = await docCol.Find(filter).ToListAsync();
        var docMap = docs.ToDictionary(d => d.GetInt64("DocumentId"));
        var attributes = await CustomEmojiAttributeHelper.ResolveAsync(mongoDatabase, docs);
        var result = new List<IDocument>(requestedIds.Count);

        foreach (var documentId in requestedIds)
        {
            if (!docMap.TryGetValue(documentId, out var d) || !attributes.TryGetValue(documentId, out var emoji))
            {
                result.Add(new TDocumentEmpty { Id = documentId });
                continue;
            }

            try
            {
                result.Add(BuildDocument(input, d, emoji));
            }
            catch (Exception)
            {
                // Match Telegram: requested IDs that are not custom emoji are
                // represented by documentEmpty instead of being omitted.
                result.Add(new TDocumentEmpty { Id = documentId });
            }
        }

        return new TVector<IDocument>(result);
    }

    private IDocument BuildDocument(IRequestInput input, BsonDocument d, TDocumentAttributeCustomEmoji emoji)
    {
        var documentId = d.GetInt64("DocumentId");
        var dcId = d.GetInt32("DcId");
        NormalizeCustomEmojiStickerSet(input, emoji);
        var attributes = StickerAttributeSerializer.Read(d)
            .Where(attribute => attribute is not TDocumentAttributeCustomEmoji and not TDocumentAttributeSticker)
            .Prepend(emoji);

        return new TDocument
        {
            Id = documentId,
            AccessHash = accessHashHelper.GenerateAccessHash(input.UserId, input.AccessHashKeyId, documentId, AccessHashType.Document),
            FileReference = fileReferenceHelper.Create(AccessHashType.Document, documentId),
            Date = d.GetInt32("Date"),
            MimeType = d.GetString("MimeType", "application/octet-stream"),
            Size = d.GetInt64("Size"),
            Thumbs = StickerSetPackReader.ReadThumbs(d),
            VideoThumbs = StickerSetPackReader.ReadVideoThumbs(d),
            // A document served with dc_id=0 points the client at a non-existent
            // datacenter; its download request then gets stuck and the client spams
            // help.getConfig trying to discover DC0 (see MessagesController/tgnet
            // updateDcSettings). Fall back to the media DC like every other builder.
            DcId = dcId > 0 ? dcId : MyTelegramConsts.MediaDcId,
            Attributes = new TVector<IDocumentAttribute>(attributes)
        };
    }

    private void NormalizeCustomEmojiStickerSet(IRequestInput input, TDocumentAttributeCustomEmoji attribute)
    {
        if (attribute.Stickerset is TInputStickerSetID stickerSet)
        {
            stickerSet.AccessHash = accessHashHelper.GenerateAccessHash(
                input.UserId,
                input.AccessHashKeyId,
                stickerSet.Id,
                AccessHashType.StickerSet);
            return;
        }

        attribute.Stickerset ??= new TInputStickerSetEmpty();
    }
}
