using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Stickers;

namespace MyTelegram.Messenger.Helpers;

internal static class CustomEmojiAttributeHelper
{
    public static async Task<Dictionary<long, TDocumentAttributeCustomEmoji>> LoadAsync(
        IMongoDatabase mongoDatabase, IEnumerable<long> ids)
    {
        var requested = ids.Where(id => id > 0).Distinct().ToList();
        if (requested.Count == 0)
        {
            return [];
        }

        var rows = await mongoDatabase.GetCollection<BsonDocument>(StickerSetMapper.DocumentCollectionName)
            .Find(Builders<BsonDocument>.Filter.In("DocumentId", requested))
            .Project(Builders<BsonDocument>.Projection.Include("DocumentId").Include("Attributes2"))
            .ToListAsync();
        return await ResolveAsync(mongoDatabase, rows);
    }

    public static async Task<Dictionary<long, TDocumentAttributeCustomEmoji>> ResolveAsync(
        IMongoDatabase database, IReadOnlyList<BsonDocument> documents)
    {
        var result = new Dictionary<long, TDocumentAttributeCustomEmoji>();
        var legacy = new Dictionary<long, TDocumentAttributeCustomEmoji>();
        var missing = new HashSet<long>();
        foreach (var document in documents)
        {
            var id = document.GetInt64("DocumentId");
            if (TryGetCustomEmojiAttribute(document, out var emoji))
            {
                result[id] = emoji;
                continue;
            }

            missing.Add(id);
            if (TryGetStickerAttributeAsCustomEmoji(document, out var sticker))
            {
                legacy[id] = sticker;
            }
        }

        if (legacy.Count > 0)
        {
            var filter = Builders<BsonDocument>.Filter;
            var sets = await database.GetCollection<BsonDocument>(StickerSetStore.CollectionName)
                .Find(filter.Eq("Emojis", true) & filter.AnyIn("DocumentIds", legacy.Keys))
                .Project(Builders<BsonDocument>.Projection.Include("DocumentIds").Include("StickerSetId").Include("TextColor"))
                .ToListAsync();
            foreach (var set in sets)
            {
                foreach (var id in set.GetInt64List("DocumentIds"))
                {
                    if (legacy.TryGetValue(id, out var sticker) && missing.Remove(id))
                    {
                        sticker.Stickerset = new TInputStickerSetID { Id = set.GetInt64("StickerSetId") };
                        sticker.TextColor = set.GetBool("TextColor");
                        result[id] = sticker;
                    }
                }
            }
        }

        if (missing.Count == 0)
        {
            return result;
        }

        var model = new BsonDocument
        {
            ["Type"] = "model",
            ["DocumentId"] = new BsonDocument("$in", new BsonArray(missing))
        };
        var gifts = await database.GetCollection<BsonDocument>("unique-star-gifts")
            .Find(new BsonDocument("Attributes", new BsonDocument("$elemMatch", model)))
            .Project(Builders<BsonDocument>.Projection.Include("Attributes"))
            .ToListAsync();
        foreach (var gift in gifts)
        {
            foreach (var attribute in gift["Attributes"].AsBsonArray.OfType<BsonDocument>())
            {
                var id = attribute.GetInt64("DocumentId");
                if (attribute.GetString("Type") == "model" && missing.Remove(id))
                {
                    result[id] = new TDocumentAttributeCustomEmoji
                    {
                        Alt = legacy.GetValueOrDefault(id)?.Alt ?? "\U0001F381",
                        Free = true,
                        Stickerset = new TInputStickerSetEmpty()
                    };
                }
            }
        }

        return result;
    }

    public static bool TryGetCustomEmojiAttribute(BsonDocument document, out TDocumentAttributeCustomEmoji attribute)
    {
        attribute = null!;
        if (!document.Contains("Attributes2") || document["Attributes2"].IsBsonNull || !document["Attributes2"].IsBsonArray)
        {
            return false;
        }

        foreach (var value in document["Attributes2"].AsBsonArray)
        {
            if (!value.IsBsonDocument)
            {
                continue;
            }

            var attrDoc = value.AsBsonDocument;
            if (!IsType(attrDoc, nameof(TDocumentAttributeCustomEmoji)))
            {
                continue;
            }

            attribute = new TDocumentAttributeCustomEmoji
            {
                Alt = attrDoc.TryGetValue("Alt", out var alt) && alt.IsString ? alt.AsString : string.Empty,
                Free = attrDoc.TryGetValue("Free", out var free) && free.IsBoolean && free.AsBoolean,
                TextColor = attrDoc.TryGetValue("TextColor", out var textColor) && textColor.IsBoolean && textColor.AsBoolean,
                Stickerset = ParseStickerSet(attrDoc)
            };
            return true;
        }

        return false;
    }

    public static bool TryGetStickerAttributeAsCustomEmoji(BsonDocument document, out TDocumentAttributeCustomEmoji attribute)
    {
        attribute = null!;
        if (!document.Contains("Attributes2") || document["Attributes2"].IsBsonNull || !document["Attributes2"].IsBsonArray)
        {
            return false;
        }

        foreach (var value in document["Attributes2"].AsBsonArray)
        {
            if (!value.IsBsonDocument)
            {
                continue;
            }

            var attrDoc = value.AsBsonDocument;
            if (!IsType(attrDoc, nameof(TDocumentAttributeSticker)))
            {
                continue;
            }

            attribute = new TDocumentAttributeCustomEmoji
            {
                Alt = attrDoc.TryGetValue("Alt", out var alt) && alt.IsString ? alt.AsString : "🎁",
                Free = true,
                Stickerset = ParseStickerSet(attrDoc)
            };
            return true;
        }

        return false;
    }

    private static IInputStickerSet ParseStickerSet(BsonDocument attrDoc)
    {
        if (!attrDoc.TryGetValue("Stickerset", out var stickerSetValue) || stickerSetValue.IsBsonNull || !stickerSetValue.IsBsonDocument)
        {
            return new TInputStickerSetEmpty();
        }

        var stickerSetDoc = stickerSetValue.AsBsonDocument;
        if (IsType(stickerSetDoc, nameof(TInputStickerSetID)))
        {
            return new TInputStickerSetID
            {
                // The driver's automapper maps a member named `Id` to the `_id` element, including
                // inside a subdocument, so a stickerset reference written through the model lands as
                // `_id` while the seeders' older rows carry `Id`. Both shapes exist in the collection
                // and `StickerAttributeSerializer` already accepts either; reading only one of them
                // yields inputStickerSetID(id = 0), which is invisible until someone long-presses the
                // emoji and the pack refuses to open.
                Id = GetInt64(stickerSetDoc, "_id", "Id"),
                AccessHash = GetInt64(stickerSetDoc, "AccessHash")
            };
        }

        if (IsType(stickerSetDoc, nameof(TInputStickerSetShortName)))
        {
            return new TInputStickerSetShortName
            {
                ShortName = stickerSetDoc.TryGetValue("ShortName", out var shortName) && shortName.IsString
                    ? shortName.AsString
                    : string.Empty
            };
        }

        return new TInputStickerSetEmpty();
    }

    private static bool IsType(BsonDocument document, string typeName)
    {
        if (!document.TryGetValue("_t", out var discriminator))
        {
            return false;
        }

        return discriminator.IsBsonArray
            ? discriminator.AsBsonArray.Any(t => t.IsString && t.AsString.EndsWith(typeName, StringComparison.Ordinal))
            : discriminator.IsString && discriminator.AsString.EndsWith(typeName, StringComparison.Ordinal);
    }

    private static long GetInt64(BsonDocument document, params string[] fieldNames)
    {
        foreach (var fieldName in fieldNames)
        {
            if (!document.TryGetValue(fieldName, out var value))
            {
                continue;
            }

            switch (value.BsonType)
            {
                case BsonType.Int64:
                    return value.AsInt64;
                case BsonType.Int32:
                    return value.AsInt32;
                case BsonType.Double:
                    return (long)value.AsDouble;
            }
        }

        return 0;
    }
}
