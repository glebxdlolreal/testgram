using System.Buffers.Binary;
using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>
/// Persisted mapping between an inline bot message identifier (<c>InputBotInlineMessageID</c> /
/// <c>InputBotInlineMessageID64</c>) and the underlying chat message sent via
/// <c>messages.sendInlineBotResult</c>.
/// </summary>
public sealed record InlineBotMessageRecord(
    int InlineMessageId,
    int DcId,
    long BotUserId,
    long AccessHash,
    long OwnerPeerId,
    PeerType ToPeerType,
    long ToPeerId,
    int MessageId,
    long SenderUserId,
    int Date);

/// <summary>
/// Stores and retrieves mappings for inline bot messages so bots can later edit them via
/// <c>messages.editInlineBotMessage</c>.
/// </summary>
public interface IInlineBotMessageStore
{
    /// <summary>
    /// Allocates a unique <c>inputBotInlineMessageID64</c>, persists the record in MongoDB, and
    /// returns the TL identifier to include in <c>updateBotInlineSend.msg_id</c>.
    /// </summary>
    Task<TInputBotInlineMessageID64> RegisterAsync(
        long botUserId,
        long ownerPeerId,
        PeerType toPeerType,
        long toPeerId,
        int messageId,
        long senderUserId,
        int date,
        int dcId = 2);

    /// <summary>
    /// Looks up a persisted inline bot message record by its allocated inline message ID.
    /// </summary>
    Task<InlineBotMessageRecord?> GetAsync(int inlineMessageId);

    Task<TInputBotInlineMessageID64> GetCallbackIdAsync(long botId, IMessageReadModel source, int dcId);

    /// <summary>
    /// Records the resolved EventFlow chat <paramref name="messageId"/> once created asynchronously
    /// by the command server.
    /// </summary>
    Task UpdateMessageIdAsync(int inlineMessageId, int messageId);

    /// <summary>
    /// Returns message IDs already linked to inline records for the given owner, destination peer,
    /// and bot so async message resolution does not bind two inline IDs to the same message.
    /// </summary>
    Task<IReadOnlyCollection<int>> GetClaimedMessageIdsAsync(long ownerPeerId, long toPeerId, long botUserId);
}

public sealed class InlineBotMessageStore(IMongoDatabase mongoDatabase)
    : IInlineBotMessageStore, ISingletonDependency
{
    public const string CollectionName = "inline_bot_messages";
    // MessageId = 0 is a legacy send, -1 a guest reply. New inline sends carry their own id.
    public const int PendingInline = -2;
    private const string CountersCollectionName = "counters";
    private const string CounterId = "inline_bot_message_id";

    private IMongoCollection<BsonDocument> Collection =>
        mongoDatabase.GetCollection<BsonDocument>(CollectionName);

    public async Task<TInputBotInlineMessageID64> RegisterAsync(
        long botUserId,
        long ownerPeerId,
        PeerType toPeerType,
        long toPeerId,
        int messageId,
        long senderUserId,
        int date,
        int dcId = 2)
    {
        var inlineMessageId = await NextInlineMessageIdAsync();
        var accessHash = GenerateAccessHash();
        var effectiveDcId = dcId > 0 ? dcId : 2;

        var doc = new BsonDocument
        {
            ["_id"] = inlineMessageId,
            ["InlineMessageId"] = inlineMessageId,
            ["DcId"] = effectiveDcId,
            ["BotUserId"] = botUserId,
            ["AccessHash"] = accessHash,
            ["OwnerPeerId"] = ownerPeerId,
            ["ToPeerType"] = (int)toPeerType,
            ["ToPeerId"] = toPeerId,
            ["MessageId"] = messageId,
            ["SenderUserId"] = senderUserId,
            ["Date"] = date
        };

        await Collection.InsertOneAsync(doc);

        return new TInputBotInlineMessageID64
        {
            DcId = effectiveDcId,
            OwnerId = ownerPeerId,
            Id = inlineMessageId,
            AccessHash = accessHash
        };
    }

    public async Task<TInputBotInlineMessageID64> GetCallbackIdAsync(long botId, IMessageReadModel source, int dcId)
    {
        if ((source.BotInlineId ?? source.GuestInlineId) is int bound)
        {
            var record = await GetAsync(bound);
            if (record == null || record.BotUserId != botId || record.OwnerPeerId != source.OwnerPeerId ||
                record.SenderUserId != source.SenderUserId || record.ToPeerId != source.ToPeerId || record.ToPeerType != source.ToPeerType ||
                record.MessageId > 0 && record.MessageId != source.MessageId)
                RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
            return new TInputBotInlineMessageID64 { Id = bound, OwnerId = source.OwnerPeerId,
                DcId = record!.DcId, AccessHash = record.AccessHash };
        }

        // Use the unique Mongo _id to converge concurrent first presses on one callback id.
        var filter = new BsonDocument("_id", $"callback:{botId}:{source.OwnerPeerId}:{source.MessageId}");
        var doc = await Collection.Find(filter).FirstOrDefaultAsync();
        if (doc == null)
        {
            var update = Builders<BsonDocument>.Update.SetOnInsert("InlineMessageId", await NextInlineMessageIdAsync())
                .SetOnInsert("DcId", dcId > 0 ? dcId : 2).SetOnInsert("AccessHash", GenerateAccessHash())
                .SetOnInsert("BotUserId", botId).SetOnInsert("OwnerPeerId", source.OwnerPeerId)
                .SetOnInsert("ToPeerType", (int)source.ToPeerType).SetOnInsert("ToPeerId", source.ToPeerId)
                .SetOnInsert("MessageId", source.MessageId).SetOnInsert("SenderUserId", source.SenderUserId)
                .SetOnInsert("Date", source.Date);
            try
            {
                doc = await Collection.FindOneAndUpdateAsync(filter, update,
                    new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After });
            }
            catch (MongoException exception) when (exception is MongoCommandException { Code: 11000 }
                or MongoWriteException { WriteError.Category: ServerErrorCategory.DuplicateKey })
            {
                // A concurrent first callback may have inserted the stable _id after our initial read.
                doc = await Collection.Find(filter).FirstOrDefaultAsync();
                if (doc == null) throw;
            }
        }
        if (GetInt64(doc, "BotUserId") != botId || GetInt64(doc, "OwnerPeerId") != source.OwnerPeerId ||
            GetInt64(doc, "ToPeerId") != source.ToPeerId || GetInt32(doc, "MessageId") != source.MessageId ||
            GetInt32(doc, "ToPeerType") != (int)source.ToPeerType || GetInt64(doc, "SenderUserId") != source.SenderUserId)
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        return new TInputBotInlineMessageID64 { Id = GetInt32(doc, "InlineMessageId"), OwnerId = source.OwnerPeerId,
            DcId = GetInt32(doc, "DcId"), AccessHash = GetInt64(doc, "AccessHash") };
    }

    public async Task<InlineBotMessageRecord?> GetAsync(int inlineMessageId)
    {
        if (inlineMessageId <= 0)
        {
            return null;
        }

        var doc = await Collection
            .Find(Builders<BsonDocument>.Filter.Eq("InlineMessageId", inlineMessageId))
            .FirstOrDefaultAsync();

        if (doc == null)
        {
            return null;
        }

        return new InlineBotMessageRecord(
            InlineMessageId: GetInt32(doc, "InlineMessageId"),
            DcId: GetInt32(doc, "DcId", defaultValue: 2),
            BotUserId: GetInt64(doc, "BotUserId"),
            AccessHash: GetInt64(doc, "AccessHash"),
            OwnerPeerId: GetInt64(doc, "OwnerPeerId"),
            ToPeerType: (PeerType)GetInt32(doc, "ToPeerType"),
            ToPeerId: GetInt64(doc, "ToPeerId"),
            MessageId: GetInt32(doc, "MessageId"),
            SenderUserId: GetInt64(doc, "SenderUserId"),
            Date: GetInt32(doc, "Date"));
    }

    public Task UpdateMessageIdAsync(int inlineMessageId, int messageId)
    {
        if (inlineMessageId <= 0 || messageId <= 0)
        {
            return Task.CompletedTask;
        }

        return Collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("InlineMessageId", inlineMessageId),
            Builders<BsonDocument>.Update.Set("MessageId", messageId));
    }

    public async Task<IReadOnlyCollection<int>> GetClaimedMessageIdsAsync(long ownerPeerId, long toPeerId, long botUserId)
    {
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("OwnerPeerId", ownerPeerId),
            Builders<BsonDocument>.Filter.Eq("ToPeerId", toPeerId),
            Builders<BsonDocument>.Filter.Eq("BotUserId", botUserId),
            Builders<BsonDocument>.Filter.Gt("MessageId", 0));

        var docs = await Collection
            .Find(filter)
            .Project(Builders<BsonDocument>.Projection.Include("MessageId"))
            .ToListAsync();

        var ids = new List<int>(docs.Count);
        foreach (var doc in docs)
        {
            var id = GetInt32(doc, "MessageId");
            if (id > 0)
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    /// <summary>
    /// Decodes both <see cref="TInputBotInlineMessageID64"/> and legacy 32-bit-packed
    /// <see cref="TInputBotInlineMessageID"/> identifiers.
    /// </summary>
    public static (bool Valid, long OwnerId, int InlineMessageId, long AccessHash, bool IsLegacy) Decode(
        IInputBotInlineMessageID? inputId)
    {
        switch (inputId)
        {
            case TInputBotInlineMessageID64 id64:
                return (id64.Id > 0, id64.OwnerId, id64.Id, id64.AccessHash, false);

            case TInputBotInlineMessageID id32:
            {
                // Legacy packing stores the 32-bit owner id in the upper 32 bits and the message id in the lower 32 bits.
                var ownerId = id32.Id >> 32;
                var msgId = unchecked((int)(id32.Id & 0xFFFFFFFFL));
                return (msgId > 0, ownerId, msgId, id32.AccessHash, true);
            }

            default:
                return (false, 0, 0, 0, false);
        }
    }

    private async Task<int> NextInlineMessageIdAsync()
    {
        var counters = mongoDatabase.GetCollection<BsonDocument>(CountersCollectionName);
        var result = await counters.FindOneAndUpdateAsync(
            Builders<BsonDocument>.Filter.Eq("_id", CounterId),
            Builders<BsonDocument>.Update.Inc("seq", 1L),
            new FindOneAndUpdateOptions<BsonDocument>
            {
                IsUpsert = true,
                ReturnDocument = ReturnDocument.After
            });

        return checked((int)GetInt64(result, "seq"));
    }

    private static long GenerateAccessHash()
    {
        Span<byte> bytes = stackalloc byte[8];
        long value;
        do
        {
            RandomNumberGenerator.Fill(bytes);
            value = BinaryPrimitives.ReadInt64LittleEndian(bytes);
        }
        while (value == 0);

        return value;
    }

    private static int GetInt32(BsonDocument doc, string name, int defaultValue = 0)
    {
        if (!doc.TryGetValue(name, out var value) || value.IsBsonNull)
        {
            return defaultValue;
        }

        return value.BsonType switch
        {
            BsonType.Int32 => value.AsInt32,
            BsonType.Int64 => (int)value.AsInt64,
            BsonType.Double => (int)value.AsDouble,
            _ => defaultValue
        };
    }

    private static long GetInt64(BsonDocument doc, string name, long defaultValue = 0)
    {
        if (!doc.TryGetValue(name, out var value) || value.IsBsonNull)
        {
            return defaultValue;
        }

        return value.BsonType switch
        {
            BsonType.Int64 => value.AsInt64,
            BsonType.Int32 => value.AsInt32,
            BsonType.Double => (long)value.AsDouble,
            _ => defaultValue
        };
    }
}
