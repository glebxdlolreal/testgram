using System.Text;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MyTelegram.Schema;

namespace MyTelegram.ReadModel.MongoDB;

/// <summary>
/// BSON serializer for <see cref="IReplyMarkup"/> that preserves backward compatibility with
/// Layer &lt;= 234 MongoDB documents persisted before the Layer 235 unified button redesign
/// (e.g. <c>TReplyInlineMarkup</c> containing <c>TKeyboardButtonRow</c> + deleted
/// <c>TKeyboardButtonCallback</c>/<c>TKeyboardButtonUrl</c>/<c>TKeyboardButtonBuy</c>/etc.,
/// and <c>TReplyKeyboardMarkup</c> containing <c>TKeyboardButton</c> without <c>Type</c>).
/// Always serializes in native Layer 237 BSON format.
/// </summary>
internal sealed class LegacyReplyMarkupBsonSerializer : SerializerBase<IReplyMarkup?>
{
    public override IReplyMarkup? Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
    {
        if (context.Reader.GetCurrentBsonType() == BsonType.Null)
        {
            context.Reader.ReadNull();
            return null;
        }

        var doc = BsonDocumentSerializer.Instance.Deserialize(context);
        return DeserializeMarkupDocument(doc);
    }

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, IReplyMarkup? value)
    {
        if (value == null)
        {
            context.Writer.WriteNull();
            return;
        }

        var concreteType = value.GetType();
        var serializer = BsonSerializer.LookupSerializer(concreteType);
        var nominalArgs = new BsonSerializationArgs { NominalType = typeof(IReplyMarkup) };
        serializer.Serialize(context, nominalArgs, value);
    }

    internal static IReplyMarkup DeserializeMarkupDocument(BsonDocument doc)
    {
        var discriminator = GetString(doc, "_t");
        return discriminator switch
        {
            nameof(TReplyInlineMarkup) => DeserializeReplyInlineMarkup(doc),
            nameof(TReplyKeyboardMarkup) => DeserializeReplyKeyboardMarkup(doc),
            nameof(TReplyKeyboardHide) => new TReplyKeyboardHide
            {
                Selective = GetBool(doc, "Selective")
            },
            nameof(TReplyKeyboardForceReply) => new TReplyKeyboardForceReply
            {
                SingleUse = GetBool(doc, "SingleUse"),
                Selective = GetBool(doc, "Selective"),
                Placeholder = GetNullableString(doc, "Placeholder")
            },
            _ => throw new FormatException($"Unknown IReplyMarkup BSON discriminator '{discriminator ?? "<null>"}'.")
        };
    }

    private static TReplyInlineMarkup DeserializeReplyInlineMarkup(BsonDocument doc)
    {
        var rows = new TVector<IKeyboardInlineButtonRow>();
        if (doc.TryGetValue("Rows", out var rowsVal) && rowsVal.BsonType == BsonType.Array)
        {
            foreach (var rowItem in rowsVal.AsBsonArray)
            {
                if (rowItem.BsonType != BsonType.Document) continue;
                var rowDoc = rowItem.AsBsonDocument;
                var buttons = new TVector<IKeyboardInlineButton>();
                if (rowDoc.TryGetValue("Buttons", out var btnsVal) && btnsVal.BsonType == BsonType.Array)
                {
                    foreach (var btnItem in btnsVal.AsBsonArray)
                    {
                        if (btnItem.BsonType != BsonType.Document) continue;
                        buttons.Add(DeserializeInlineButton(btnItem.AsBsonDocument));
                    }
                }

                rows.Add(new TKeyboardInlineButtonRow { Buttons = buttons });
            }
        }

        return new TReplyInlineMarkup
        {
            ForceReply = GetBool(doc, "ForceReply"),
            Rows = rows
        };
    }

    private static TReplyKeyboardMarkup DeserializeReplyKeyboardMarkup(BsonDocument doc)
    {
        var rows = new TVector<IKeyboardButtonRow>();
        if (doc.TryGetValue("Rows", out var rowsVal) && rowsVal.BsonType == BsonType.Array)
        {
            foreach (var rowItem in rowsVal.AsBsonArray)
            {
                if (rowItem.BsonType != BsonType.Document) continue;
                var rowDoc = rowItem.AsBsonDocument;
                var buttons = new TVector<IKeyboardButton>();
                if (rowDoc.TryGetValue("Buttons", out var btnsVal) && btnsVal.BsonType == BsonType.Array)
                {
                    foreach (var btnItem in btnsVal.AsBsonArray)
                    {
                        if (btnItem.BsonType != BsonType.Document) continue;
                        buttons.Add(DeserializeReplyButton(btnItem.AsBsonDocument));
                    }
                }

                rows.Add(new TKeyboardButtonRow { Buttons = buttons });
            }
        }

        return new TReplyKeyboardMarkup
        {
            Resize = GetBool(doc, "Resize"),
            SingleUse = GetBool(doc, "SingleUse"),
            Selective = GetBool(doc, "Selective"),
            Persistent = GetBool(doc, "Persistent"),
            ForceReply = GetBool(doc, "ForceReply"),
            Placeholder = GetNullableString(doc, "Placeholder"),
            Rows = rows
        };
    }

    private static IKeyboardInlineButton DeserializeInlineButton(BsonDocument doc)
    {
        var disc = GetString(doc, "_t");
        var style = DeserializeSubObject<IKeyboardButtonStyle>(doc, "Style");
        var text = GetString(doc, "Text") ?? string.Empty;

        if (disc == nameof(TKeyboardInlineButton) && doc.TryGetValue("Type", out var typeVal) && typeVal.BsonType == BsonType.Document)
        {
            var type = DeserializeSubObject<IInlineButtonType>(doc, "Type")
                       ?? new TInlineButtonTypeCallback { Data = ReadOnlyMemory<byte>.Empty };
            return new TKeyboardInlineButton { Style = style, Text = text, Type = type };
        }

        IInlineButtonType inlineType = disc switch
        {
            "TKeyboardButtonCallback" => new TInlineButtonTypeCallback
            {
                RequiresPassword = GetBool(doc, "RequiresPassword"),
                Data = GetBytes(doc, "Data")
            },
            "TKeyboardButtonUrl" => new TInlineButtonTypeUrl
            {
                Url = GetString(doc, "Url") ?? string.Empty
            },
            "TKeyboardButtonBuy" => new TInlineButtonTypeBuy(),
            "TKeyboardButtonGame" => new TInlineButtonTypeGame(),
            "TKeyboardButtonWebView" => new TInlineButtonTypeWebView
            {
                Url = GetString(doc, "Url") ?? string.Empty
            },
            "TKeyboardButtonCopy" => new TInlineButtonTypeCopy
            {
                CopyText = GetString(doc, "CopyText") ?? string.Empty
            },
            "TKeyboardButtonSwitchInline" => new TInlineButtonTypeSwitchInline
            {
                SamePeer = GetBool(doc, "SamePeer"),
                Query = GetString(doc, "Query") ?? string.Empty,
                PeerTypes = DeserializeSubVector<IInlineQueryPeerType>(doc, "PeerTypes")
            },
            "TKeyboardButtonUrlAuth" => new TInlineButtonTypeUrlAuth
            {
                FwdText = GetNullableString(doc, "FwdText"),
                Url = GetString(doc, "Url") ?? string.Empty,
                ButtonId = GetInt(doc, "ButtonId")
            },
            "TInputKeyboardButtonUrlAuth" => new TInputInlineButtonTypeUrlAuth
            {
                RequestWriteAccess = GetBool(doc, "RequestWriteAccess"),
                FwdText = GetNullableString(doc, "FwdText"),
                Url = GetString(doc, "Url") ?? string.Empty,
                Bot = DeserializeSubObject<IInputUser>(doc, "Bot")
            },
            "TKeyboardButtonUserProfile" => new TInlineButtonTypeUserProfile
            {
                UserId = GetLong(doc, "UserId")
            },
            "TInputKeyboardButtonUserProfile" => new TInputInlineButtonTypeUserProfile
            {
                UserId = DeserializeSubObject<IInputUser>(doc, "UserId") ?? new TInputUserEmpty()
            },
            _ => new TInlineButtonTypeCallback { Data = ReadOnlyMemory<byte>.Empty }
        };

        return new TKeyboardInlineButton
        {
            Style = style,
            Text = text,
            Type = inlineType
        };
    }

    private static IKeyboardButton DeserializeReplyButton(BsonDocument doc)
    {
        var disc = GetString(doc, "_t");
        var style = DeserializeSubObject<IKeyboardButtonStyle>(doc, "Style");
        var text = GetString(doc, "Text") ?? string.Empty;

        if (disc == nameof(TKeyboardButton) && doc.TryGetValue("Type", out var typeVal) && typeVal.BsonType == BsonType.Document)
        {
            var type = DeserializeSubObject<IButtonType>(doc, "Type") ?? new TButtonTypeDefault();
            return new TKeyboardButton { Style = style, Text = text, Type = type };
        }

        IButtonType buttonType = disc switch
        {
            nameof(TKeyboardButton) => new TButtonTypeDefault(),
            "TKeyboardButtonRequestPhone" => new TButtonTypeRequestPhone(),
            "TKeyboardButtonRequestGeoLocation" => new TButtonTypeRequestGeoLocation(),
            "TKeyboardButtonRequestPoll" => new TButtonTypeRequestPoll
            {
                Quiz = GetNullableBool(doc, "Quiz")
            },
            "TKeyboardButtonRequestPeer" => new TButtonTypeRequestPeer
            {
                ButtonId = GetInt(doc, "ButtonId"),
                PeerType = DeserializeSubObject<IRequestPeerType>(doc, "PeerType") ?? new TRequestPeerTypeUser(),
                MaxQuantity = GetInt(doc, "MaxQuantity")
            },
            "TInputKeyboardButtonRequestPeer" => new TInputButtonTypeRequestPeer
            {
                NameRequested = GetBool(doc, "NameRequested"),
                UsernameRequested = GetBool(doc, "UsernameRequested"),
                PhotoRequested = GetBool(doc, "PhotoRequested"),
                ButtonId = GetInt(doc, "ButtonId"),
                PeerType = DeserializeSubObject<IRequestPeerType>(doc, "PeerType") ?? new TRequestPeerTypeUser(),
                MaxQuantity = GetInt(doc, "MaxQuantity")
            },
            "TKeyboardButtonSimpleWebView" => new TButtonTypeSimpleWebView
            {
                Url = GetString(doc, "Url") ?? string.Empty
            },
            _ => new TButtonTypeDefault()
        };

        return new TKeyboardButton
        {
            Style = style,
            Text = text,
            Type = buttonType
        };
    }

    private static T? DeserializeSubObject<T>(BsonDocument doc, string fieldName) where T : class
    {
        if (!doc.TryGetValue(fieldName, out var val) || val.BsonType != BsonType.Document)
        {
            return null;
        }

        using var reader = new BsonDocumentReader(val.AsBsonDocument);
        var subCtx = BsonDeserializationContext.CreateRoot(reader);
        return BsonSerializer.LookupSerializer<T>().Deserialize(subCtx);
    }

    private static TVector<T>? DeserializeSubVector<T>(BsonDocument doc, string fieldName) where T : class
    {
        if (!doc.TryGetValue(fieldName, out var val) || val.BsonType != BsonType.Array)
        {
            return null;
        }

        var result = new TVector<T>();
        var itemSerializer = BsonSerializer.LookupSerializer<T>();
        foreach (var item in val.AsBsonArray)
        {
            if (item.BsonType != BsonType.Document) continue;
            using var reader = new BsonDocumentReader(item.AsBsonDocument);
            var subCtx = BsonDeserializationContext.CreateRoot(reader);
            result.Add(itemSerializer.Deserialize(subCtx));
        }

        return result;
    }

    private static ReadOnlyMemory<byte> GetBytes(BsonDocument doc, string fieldName)
    {
        if (!doc.TryGetValue(fieldName, out var val) || val.IsBsonNull)
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        return val.BsonType switch
        {
            BsonType.Binary => val.AsBsonBinaryData.Bytes,
            // Layer <= 224 TKeyboardButtonCallback.Data was a C# string (UTF-8 persisted directly in BSON).
            BsonType.String => Encoding.UTF8.GetBytes(val.AsString),
            BsonType.Array => val.AsBsonArray.Select(x => (byte)x.ToInt32()).ToArray(),
            _ => ReadOnlyMemory<byte>.Empty
        };
    }

    private static string? GetString(BsonDocument doc, string fieldName) =>
        doc.TryGetValue(fieldName, out var v) && v.BsonType == BsonType.String ? v.AsString : null;

    private static string? GetNullableString(BsonDocument doc, string fieldName) =>
        doc.TryGetValue(fieldName, out var v) && v.BsonType == BsonType.String ? v.AsString : null;

    private static bool GetBool(BsonDocument doc, string fieldName) =>
        doc.TryGetValue(fieldName, out var v) && v.BsonType == BsonType.Boolean && v.AsBoolean;

    private static bool? GetNullableBool(BsonDocument doc, string fieldName) =>
        doc.TryGetValue(fieldName, out var v) && v.BsonType == BsonType.Boolean ? v.AsBoolean : null;

    private static int GetInt(BsonDocument doc, string fieldName) =>
        doc.TryGetValue(fieldName, out var v) && v.IsNumeric ? v.ToInt32() : 0;

    private static long GetLong(BsonDocument doc, string fieldName) =>
        doc.TryGetValue(fieldName, out var v) && v.IsNumeric ? v.ToInt64() : 0L;
}
