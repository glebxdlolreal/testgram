namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Stickers;

/// <summary>
/// Get available message reactions
/// See https://corefork.telegram.org/method/messages.getAvailableReactions
/// </summary>
internal sealed class GetAvailableReactionsHandler : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetAvailableReactions, MyTelegram.Schema.Messages.IAvailableReactions>
{
    private readonly IMongoDatabase _database;
    private readonly IAccessHashHelper2 _accessHashHelper;
    private readonly IFileReferenceHelper _fileReferenceHelper;

    public GetAvailableReactionsHandler(IMongoDatabase database, IAccessHashHelper2 accessHashHelper,
        IFileReferenceHelper fileReferenceHelper)
    {
        _database = database;
        _accessHashHelper = accessHashHelper;
        _fileReferenceHelper = fileReferenceHelper;
    }

    protected override async Task<MyTelegram.Schema.Messages.IAvailableReactions> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetAvailableReactions obj)
    {
        // Load reactions from MongoDB
        var collection = _database.GetCollection<BsonDocument>("reactions");
        var filter = Builders<BsonDocument>.Filter.Empty;
        var sort = Builders<BsonDocument>.Sort.Ascending("Order");
        var reactionDocs = await collection.Find(filter).Sort(sort).ToListAsync();

        // Convert MongoDB documents to TAvailableReaction objects
        var reactions = new List<TAvailableReaction>();
        foreach (var doc in reactionDocs)
        {
            if (doc.GetString("Reaction").Length == 0 || !HasAsset(doc, "StaticIcon") ||
                !HasAsset(doc, "AppearAnimation") || !HasAsset(doc, "SelectAnimation") ||
                !HasAsset(doc, "ActivateAnimation") || !HasAsset(doc, "EffectAnimation"))
            {
                continue;
            }

            var hasEffectPair = HasAsset(doc, "AroundAnimation") && HasAsset(doc, "CenterIcon");
            var reaction = new TAvailableReaction
            {
                Reaction = doc.GetString("Reaction"),
                Title = doc.GetString("Title"),
                Inactive = doc.GetBool("Inactive"),
                Premium = doc.GetBool("Premium"),
                StaticIcon = ConvertToDocument(input, doc["StaticIcon"].AsBsonDocument),
                AppearAnimation = ConvertToDocument(input, doc["AppearAnimation"].AsBsonDocument),
                SelectAnimation = ConvertToDocument(input, doc["SelectAnimation"].AsBsonDocument),
                ActivateAnimation = ConvertToDocument(input, doc["ActivateAnimation"].AsBsonDocument),
                EffectAnimation = ConvertToDocument(input, doc["EffectAnimation"].AsBsonDocument),
                AroundAnimation = hasEffectPair ? ConvertToDocument(input, doc["AroundAnimation"].AsBsonDocument) : null,
                CenterIcon = hasEffectPair ? ConvertToDocument(input, doc["CenterIcon"].AsBsonDocument) : null
            };
            reactions.Add(reaction);
        }

        // Calculate hash. Must be reproducible across processes, so string.GetHashCode() (randomized
        // per process in .NET) cannot be used here.
        var hash = TelegramHashHelper.GetInt32Hash(reactions.SelectMany(GetHashValues));

        // Check if client has same hash
        if (obj.Hash != 0 && obj.Hash == hash)
            return new TAvailableReactionsNotModified();

        return new TAvailableReactions
        {
            Reactions = new TVector<IAvailableReaction>(reactions),
            Hash = hash
        };
    }

    private static bool HasAsset(BsonDocument row, string name) =>
        row.TryGetValue(name, out var value) && value is BsonDocument asset && asset.GetInt64("Id") != 0;

    private static IEnumerable<long> GetHashValues(TAvailableReaction reaction)
    {
        yield return TelegramHashHelper.GetStringNumber(reaction.Reaction);
        yield return TelegramHashHelper.GetStringNumber(reaction.Title);
        yield return reaction.CalculateFlags();
        var assets = new[]
        {
            reaction.StaticIcon, reaction.AppearAnimation, reaction.SelectAnimation, reaction.ActivateAnimation,
            reaction.EffectAnimation, reaction.AroundAnimation, reaction.CenterIcon
        };
        foreach (var asset in assets.OfType<TDocument>())
        {
            yield return asset.Id >> 31;
            yield return asset.Id & 0x7FFFFFFF;
        }
    }

    private TDocument ConvertToDocument(IRequestInput input, BsonDocument doc)
    {
        var documentId = doc.GetInt64("Id");
        var mimeType = doc.GetString("MimeType", "application/octet-stream");
        var dcId = doc.GetInt32("DcId");
        return new TDocument
        {
            Id = documentId,
            AccessHash = _accessHashHelper.GenerateAccessHash(input.UserId, input.AccessHashKeyId, documentId, AccessHashType.Document),
            // Minted rather than read from the row: the seeded value was a random constant, and the row
            // no longer carries the field at all. See https://corefork.telegram.org/api/file-references
            FileReference = _fileReferenceHelper.Create(AccessHashType.Document, documentId),
            Date = doc.GetInt32("Date"),
            MimeType = mimeType,
            Size = doc.GetInt64("Size"),
            Thumbs = StickerSetPackReader.ReadThumbs(doc),
            VideoThumbs = StickerSetPackReader.ReadVideoThumbs(doc),
            DcId = dcId > 0 ? dcId : MyTelegramConsts.MediaDcId,
            Attributes = BuildAttributes(mimeType)
        };
    }

    private static TVector<IDocumentAttribute> BuildAttributes(string mimeType)
    {
        if (mimeType == "application/x-tgsticker")
        {
            return
            [
                new TDocumentAttributeImageSize { W = 512, H = 512 },
                new TDocumentAttributeFilename { FileName = "AnimatedSticker.tgs" }
            ];
        }

        return [];
    }
}
