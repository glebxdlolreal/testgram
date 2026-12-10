using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services;

public sealed record FactCheckEditorInfo(bool CanEdit, string CountryCode);

internal static class FactCheckHelper
{
    public const string CollectionName = "message_factchecks";
    public const string EditorsCollectionName = "factcheckers";

    /// <summary>
    /// Maximum length of a fact-check text in UTF-16 code units, matching
    /// <c>appConfig.factcheck_length_limit</c>, Android (<c>FactCheckController</c>),
    /// tdesktop (<c>EditFactcheckBox</c>), Unigram, iOS and TDLib.
    /// See https://corefork.telegram.org/api/factcheck
    /// </summary>
    public const int FactCheckLengthLimit = 1024;

    /// <summary>Upper bound for a single <c>messages.getFactCheck</c> batch.</summary>
    public const int MaxGetFactCheckBatchSize = 200;

    /// <summary>
    /// Default ISO 3166-1 alpha-2 country code used when a <c>factcheckers</c> entry does not
    /// specify one. Clients always expect a non-empty 2-letter code on loaded fact-checks when
    /// rendering the localized country footer/toast.
    /// </summary>
    public const string DefaultCountryCode = "US";

    private static readonly ConditionalWeakTable<IMongoDatabase, object> IndexedDatabases = new();

    private static string DocId(long ownerPeerId, int messageId) => $"{ownerPeerId}:{messageId}";

    public static string Key(long ownerPeerId, int messageId) => DocId(ownerPeerId, messageId);

    public static void EnsureIndexes(IMongoDatabase database)
    {
        if (IndexedDatabases.TryGetValue(database, out _))
        {
            return;
        }

        IndexedDatabases.GetValue(database, _ => new object());
        try
        {
            var factChecks = database.GetCollection<BsonDocument>(CollectionName);
            factChecks.Indexes.CreateOne(new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("OwnerPeerId").Ascending("MessageId"),
                new CreateIndexOptions { Name = "idx_owner_message" }));

            var editors = database.GetCollection<BsonDocument>(EditorsCollectionName);
            editors.Indexes.CreateOne(new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("UserId"),
                new CreateIndexOptions { Name = "idx_user_id" }));
        }
        catch
        {
            // Mocked IMongoDatabase instances in unit tests or transient index-creation races
            // must not break normal read/write paths.
        }
    }

    public static Task<bool> CanEditFactCheckAsync(
        IMongoDatabase database,
        long userId,
        CancellationToken cancellationToken = default)
    {
        return GetEditorInfoAsync(database, userId, cancellationToken)
            .ContinueWith(t => t.Result.CanEdit, cancellationToken, TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
    }

    public static async Task<FactCheckEditorInfo> GetEditorInfoAsync(
        IMongoDatabase database,
        long userId,
        CancellationToken cancellationToken = default)
    {
        if (userId <= 0 || userId is >= MyTelegramConsts.BotUserInitId and <= MyTelegramConsts.ChatIdInitId)
        {
            return new FactCheckEditorInfo(false, DefaultCountryCode);
        }

        EnsureIndexes(database);
        var builder = Builders<BsonDocument>.Filter;
        var doc = await database.GetCollection<BsonDocument>(EditorsCollectionName)
            .Find(builder.Or(
                builder.Eq("_id", userId),
                builder.Eq("_id", userId.ToString()),
                builder.Eq("UserId", userId)))
            .FirstOrDefaultAsync(cancellationToken);

        if (doc == null)
        {
            return new FactCheckEditorInfo(false, DefaultCountryCode);
        }

        var canEdit = IsFlagEnabled(doc, "Enabled") && IsFlagEnabled(doc, "CanEditFactcheck");
        var rawCountry = GetString(doc, "Country");
        if (string.IsNullOrWhiteSpace(rawCountry))
        {
            rawCountry = GetString(doc, "CountryCode");
        }

        return new FactCheckEditorInfo(canEdit, NormalizeCountryCode(rawCountry));
    }

    public static string NormalizeCountryCode(string? countryCode)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return DefaultCountryCode;
        }

        var trimmed = countryCode.Trim();
        if (trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && char.IsAsciiLetter(trimmed[1]))
        {
            return trimmed.ToUpperInvariant();
        }

        return DefaultCountryCode;
    }

    /// <summary>
    /// Validates and normalizes the text and entities of a fact-check per
    /// <a href="https://corefork.telegram.org/api/factcheck">factcheck »</a> and TDLib.
    /// </summary>
    public static TTextWithEntities PrepareFactCheckText(ITextWithEntities? input, IAppConfigHelper? appConfigHelper = null)
    {
        if (input is not TTextWithEntities textWithEntities || string.IsNullOrWhiteSpace(textWithEntities.Text))
        {
            RpcErrors.RpcErrors400.MessageEmpty.ThrowRpcError();
            return new TTextWithEntities { Text = string.Empty, Entities = [] };
        }

        var plainText = textWithEntities.Text;
        var limit = appConfigHelper?.GetInt32Value("factcheck_length_limit", FactCheckLengthLimit) ?? FactCheckLengthLimit;
        if (plainText.Length > limit)
        {
            RpcErrors.RpcErrors400.InputTextTooLong.ThrowRpcError();
        }

        // Validate bounds, surrogate safety, max entity count, and URL schemes before normalization.
        MessageEntityValidator.Validate(plainText, textWithEntities.Entities);

        var normalized = MessageEntityNormalizer.Normalize(plainText, textWithEntities.Entities);
        var supported = normalized
            .Where(IsSupportedFactCheckEntity)
            .ToList();

        return new TTextWithEntities
        {
            Text = plainText,
            Entities = new TVector<IMessageEntity>(supported),
        };
    }

    private static bool IsSupportedFactCheckEntity(IMessageEntity entity)
    {
        return entity is TMessageEntityBold
            or TMessageEntityItalic
            or TMessageEntityTextUrl
            or TMessageEntityUrl;
    }

    /// <summary>
    /// Checks whether a message's kind and media type may carry a fact-check, matching TDLib
    /// (<c>can_message_content_have_fact_check</c>), tdesktop (<c>Factchecks::canEdit</c>), and
    /// Android (<c>MessageObject.isFactCheckable</c>).
    /// </summary>
    public static bool CanMessageHaveFactCheck(IMessageReadModel readModel)
    {
        if (readModel.SendMessageType == SendMessageType.MessageService ||
            readModel.FromScheduled ||
            readModel.IsQuickReplyMessage ||
            readModel.SuggestedPost != null)
        {
            return false;
        }

        var media = readModel.Media2 ?? readModel.Media.ToTObject<IMessageMedia>();
        return IsMediaAllowedForFactCheck(media);
    }

    public static bool CanMessageHaveFactCheck(MessageItem item)
    {
        if (item.SendMessageType == SendMessageType.MessageService ||
            item.FromScheduled ||
            item.ScheduleDate.HasValue ||
            item.QuickReplyItem != null ||
            item.SuggestedPost != null)
        {
            return false;
        }

        return IsMediaAllowedForFactCheck(item.Media);
    }

    public static bool IsMediaAllowedForFactCheck(IMessageMedia? media)
    {
        switch (media)
        {
            case null:
            case TMessageMediaEmpty:
            case TMessageMediaWebPage:
                return true;

            case TMessageMediaPhoto photo:
                return !photo.TtlSeconds.HasValue;

            case TMessageMediaDocument documentMedia:
                if (documentMedia.TtlSeconds.HasValue)
                {
                    return false;
                }

                if (documentMedia.Document is TDocument doc && doc.Attributes != null)
                {
                    foreach (var attr in doc.Attributes)
                    {
                        if (attr is TDocumentAttributeSticker or TDocumentAttributeVideo { RoundMessage: true })
                        {
                            return false;
                        }
                    }
                }

                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Resolves the canonical broadcast channel post key for a forwarded message (including
    /// auto-forwards into linked discussion groups) so forwarded copies inherit the source post's
    /// fact-check.
    /// </summary>
    public static bool TryGetForwardedChannelPostKey(
        MessageFwdHeader? fwdHeader,
        out (long OwnerPeerId, int MessageId) key)
    {
        if (fwdHeader?.FromId is { PeerType: PeerType.Channel } fromChannel &&
            fwdHeader.ChannelPost is > 0)
        {
            key = (fromChannel.PeerId, fwdHeader.ChannelPost.Value);
            return true;
        }

        key = default;
        return false;
    }

    public static async Task<BsonDocument?> FindAsync(IMongoDatabase database, long ownerPeerId, int messageId)
    {
        EnsureIndexes(database);
        return await database.GetCollection<BsonDocument>(CollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("_id", DocId(ownerPeerId, messageId)))
            .FirstOrDefaultAsync();
    }

    public static BsonDocument? Find(IMongoDatabase database, long ownerPeerId, int messageId)
    {
        EnsureIndexes(database);
        return database.GetCollection<BsonDocument>(CollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("_id", DocId(ownerPeerId, messageId)))
            .FirstOrDefault();
    }

    public static IReadOnlyCollection<BsonDocument> FindMany(
        IMongoDatabase database,
        IReadOnlyCollection<(long OwnerPeerId, int MessageId)> keys)
    {
        if (keys.Count == 0)
        {
            return [];
        }

        EnsureIndexes(database);
        var collection = database.GetCollection<BsonDocument>(CollectionName);
        if (collection == null)
        {
            return [];
        }

        var filter = BuildKeysFilter(keys);
        return collection
            .Find(filter)
            .ToList();
    }

    public static async Task<IReadOnlyCollection<BsonDocument>> FindManyAsync(
        IMongoDatabase database,
        IReadOnlyCollection<(long OwnerPeerId, int MessageId)> keys,
        CancellationToken cancellationToken = default)
    {
        if (keys.Count == 0)
        {
            return [];
        }

        EnsureIndexes(database);
        var collection = database.GetCollection<BsonDocument>(CollectionName);
        if (collection == null)
        {
            return [];
        }

        var filter = BuildKeysFilter(keys);
        return await collection
            .Find(filter)
            .ToListAsync(cancellationToken);
    }

    public static async Task<IReadOnlyCollection<BsonDocument>> FindManyAsync(
        IMongoDatabase database,
        long ownerPeerId,
        IReadOnlyCollection<int> messageIds,
        CancellationToken cancellationToken = default)
    {
        if (messageIds.Count == 0)
        {
            return [];
        }

        EnsureIndexes(database);
        var collection = database.GetCollection<BsonDocument>(CollectionName);
        if (collection == null)
        {
            return [];
        }

        return await collection
            .Find(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("OwnerPeerId", ownerPeerId),
                Builders<BsonDocument>.Filter.In("MessageId", messageIds.Distinct())))
            .ToListAsync(cancellationToken);
    }

    public static async Task<BsonDocument> UpsertAsync(
        IMongoDatabase database,
        long ownerPeerId,
        int messageId,
        ITextWithEntities text,
        string countryCode,
        long editorUserId,
        int date,
        CancellationToken cancellationToken = default)
    {
        EnsureIndexes(database);
        var normalizedCountry = NormalizeCountryCode(countryCode);
        var textData = SerializeText(text);
        var plainText = ExtractPlainText(text);
        var hash = ComputeHash(ownerPeerId, messageId, normalizedCountry, textData);
        var doc = new BsonDocument
        {
            ["_id"] = DocId(ownerPeerId, messageId),
            ["OwnerPeerId"] = ownerPeerId,
            ["MessageId"] = messageId,
            ["Country"] = normalizedCountry,
            ["Text"] = plainText,
            ["TextData"] = textData,
            ["Hash"] = hash,
            ["EditorUserId"] = editorUserId,
            ["Date"] = date,
        };

        await database.GetCollection<BsonDocument>(CollectionName).ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", DocId(ownerPeerId, messageId)),
            doc,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
        return doc;
    }

    public static async Task<bool> DeleteAsync(
        IMongoDatabase database,
        long ownerPeerId,
        int messageId,
        CancellationToken cancellationToken = default)
    {
        EnsureIndexes(database);
        var result = await database.GetCollection<BsonDocument>(CollectionName)
            .DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("_id", DocId(ownerPeerId, messageId)), cancellationToken);
        return result.DeletedCount > 0;
    }

    public static async Task DeleteManyAsync(
        IMongoDatabase database,
        long ownerPeerId,
        IReadOnlyCollection<int> messageIds,
        CancellationToken cancellationToken = default)
    {
        if (messageIds.Count == 0)
        {
            return;
        }

        EnsureIndexes(database);
        var collection = database.GetCollection<BsonDocument>(CollectionName);
        if (collection == null)
        {
            return;
        }

        await collection
            .DeleteManyAsync(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("OwnerPeerId", ownerPeerId),
                Builders<BsonDocument>.Filter.In("MessageId", messageIds.Distinct())), cancellationToken);
    }

    public static async Task DeleteByOwnerAsync(
        IMongoDatabase database,
        long ownerPeerId,
        CancellationToken cancellationToken = default)
    {
        EnsureIndexes(database);
        var collection = database.GetCollection<BsonDocument>(CollectionName);
        if (collection == null)
        {
            return;
        }

        await collection
            .DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("OwnerPeerId", ownerPeerId), cancellationToken);
    }

    public static TFactCheck ToFactCheck(BsonDocument doc, bool needCheck)
    {
        var hash = GetInt64(doc, "Hash");
        if (hash == 0)
        {
            hash = 1L;
        }

        if (needCheck)
        {
            return new TFactCheck
            {
                NeedCheck = true,
                Country = null,
                Text = null,
                Hash = hash,
            };
        }

        return new TFactCheck
        {
            NeedCheck = false,
            Country = NormalizeCountryCode(GetString(doc, "Country")),
            Text = DeserializeText(doc),
            Hash = hash,
        };
    }

    /// <summary>
    /// Positional empty sentinel returned by <c>messages.getFactCheck</c> when a requested message
    /// has no fact-check (or its fact-check was deleted). TDLib (<c>FactCheck::get_fact_check</c>),
    /// tdesktop, iOS, Android, tweb and telegram-tt all require <c>result.Count == msg_id.Count</c>
    /// and interpret <c>hash == 0</c> with <c>need_check == false</c> as "no fact-check".
    /// </summary>
    public static TFactCheck CreateEmptyFactCheck() =>
        new()
        {
            NeedCheck = false,
            Country = null,
            Text = null,
            Hash = 0L,
        };

    public static string ExtractPlainText(ITextWithEntities? text) =>
        text is TTextWithEntities { Text: not null } textWithEntities ? textWithEntities.Text : string.Empty;

    public static long GetInt64(BsonDocument doc, string fieldName, long defaultValue = 0L)
    {
        if (!doc.TryGetValue(fieldName, out var value) || value == null || value.IsBsonNull)
        {
            return defaultValue;
        }

        return value.BsonType switch
        {
            BsonType.Int64 => value.AsInt64,
            BsonType.Int32 => value.AsInt32,
            BsonType.Double => (long)value.AsDouble,
            BsonType.String when long.TryParse(value.AsString, out var parsed) => parsed,
            _ => defaultValue,
        };
    }

    public static int GetInt32(BsonDocument doc, string fieldName, int defaultValue = 0)
    {
        if (!doc.TryGetValue(fieldName, out var value) || value == null || value.IsBsonNull)
        {
            return defaultValue;
        }

        return value.BsonType switch
        {
            BsonType.Int32 => value.AsInt32,
            BsonType.Int64 => (int)value.AsInt64,
            BsonType.Double => (int)value.AsDouble,
            BsonType.String when int.TryParse(value.AsString, out var parsed) => parsed,
            _ => defaultValue,
        };
    }

    public static string GetString(BsonDocument doc, string fieldName, string defaultValue = "")
    {
        if (!doc.TryGetValue(fieldName, out var value) || value == null || value.IsBsonNull)
        {
            return defaultValue;
        }

        return value.IsString ? value.AsString : defaultValue;
    }

    private static FilterDefinition<BsonDocument> BuildKeysFilter(
        IReadOnlyCollection<(long OwnerPeerId, int MessageId)> keys)
    {
        var builder = Builders<BsonDocument>.Filter;
        var filters = keys
            .GroupBy(p => p.OwnerPeerId)
            .Select(p => builder.And(
                builder.Eq("OwnerPeerId", p.Key),
                builder.In("MessageId", p.Select(k => k.MessageId).Distinct())))
            .ToList();

        return filters.Count == 1 ? filters[0] : builder.Or(filters);
    }

    private static byte[] SerializeText(ITextWithEntities text)
    {
        if (text is TTextWithEntities textWithEntities)
        {
            textWithEntities.Entities ??= [];
        }

        var writer = new ArrayBufferWriter<byte>();
        text.Serialize(writer);
        return writer.WrittenSpan.ToArray();
    }

    private static ITextWithEntities DeserializeText(BsonDocument doc)
    {
        if (doc.TryGetValue("TextData", out var textData) && textData.IsBsonBinaryData)
        {
            ReadOnlyMemory<byte> buffer = textData.AsByteArray;
            var deserialized = buffer.Read<ITextWithEntities>();
            if (deserialized is TTextWithEntities tText)
            {
                tText.Text ??= string.Empty;
                tText.Entities ??= [];
            }

            return deserialized;
        }

        return new TTextWithEntities
        {
            Text = GetString(doc, "Text"),
            Entities = [],
        };
    }

    public static long ComputeHash(long ownerPeerId, int messageId, string countryCode, byte[] textData)
    {
        var countryBytes = Encoding.UTF8.GetBytes(countryCode);
        var hashInput = new byte[sizeof(long) + sizeof(int) + sizeof(int) + countryBytes.Length + textData.Length];
        var offset = 0;
        BinaryPrimitives.WriteInt64LittleEndian(hashInput.AsSpan(offset, sizeof(long)), ownerPeerId);
        offset += sizeof(long);
        BinaryPrimitives.WriteInt32LittleEndian(hashInput.AsSpan(offset, sizeof(int)), messageId);
        offset += sizeof(int);
        BinaryPrimitives.WriteInt32LittleEndian(hashInput.AsSpan(offset, sizeof(int)), countryBytes.Length);
        offset += sizeof(int);
        countryBytes.CopyTo(hashInput, offset);
        offset += countryBytes.Length;
        textData.CopyTo(hashInput, offset);

        var digest = SHA256.HashData(hashInput);
        var hash = BinaryPrimitives.ReadInt64LittleEndian(digest);
        // Zero means "empty / deleted fact-check" in TDLib and clients; never mint a zero hash.
        return hash == 0 ? 1L : hash;
    }

    private static bool IsFlagEnabled(BsonDocument doc, string fieldName)
    {
        if (!doc.TryGetValue(fieldName, out var value))
        {
            return true;
        }

        if (value == null || value.IsBsonNull)
        {
            return false;
        }

        return value.BsonType switch
        {
            BsonType.Boolean => value.AsBoolean,
            BsonType.Int32 => value.AsInt32 != 0,
            BsonType.Int64 => value.AsInt64 != 0,
            _ => true,
        };
    }
}
