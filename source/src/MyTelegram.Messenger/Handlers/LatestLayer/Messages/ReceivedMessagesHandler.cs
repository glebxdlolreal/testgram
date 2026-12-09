using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Push;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Confirms receipt of messages by a client and cancels pending PUSH notifications for inbox
/// messages up to <c>max_id</c>.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.receivedMessages"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ReceivedMessagesHandler(
    IMongoDatabase mongoDatabase,
    IPushDeliveryReceiptStore deliveryReceiptStore)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestReceivedMessages, TVector<MyTelegram.Schema.IReceivedNotifyMessage>>
{
    public const string StateCollectionName = "received_messages_state";
    private const string MessagesCollectionName = "eventflow-messagereadmodel";
    private const int MaxReturnedMessages = 200;

    protected override async Task<TVector<IReceivedNotifyMessage>> HandleCoreAsync(
        IRequestInput input,
        RequestReceivedMessages obj)
    {
        if (obj.MaxId <= 0)
        {
            return [];
        }

        var stateKey = $"{input.UserId}:{input.PermAuthKeyId}";
        var stateCollection = mongoDatabase.GetCollection<BsonDocument>(StateCollectionName);
        var stateFilter = Builders<BsonDocument>.Filter.Eq("_id", stateKey);

        var stateDoc = await stateCollection.Find(stateFilter).FirstOrDefaultAsync();
        var lastConfirmedMaxId = GetInt32(stateDoc, "LastMaxId");
        if (obj.MaxId <= lastConfirmedMaxId)
        {
            return [];
        }

        var messagesCollection = mongoDatabase.GetCollection<BsonDocument>(MessagesCollectionName);
        var messageFilter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("OwnerPeerId", input.UserId),
            Builders<BsonDocument>.Filter.Eq("Out", false),
            Builders<BsonDocument>.Filter.Gt("MessageId", lastConfirmedMaxId),
            Builders<BsonDocument>.Filter.Lte("MessageId", obj.MaxId));

        var messageDocs = await messagesCollection
            .Find(messageFilter)
            .Sort(Builders<BsonDocument>.Sort.Ascending("MessageId"))
            .Limit(MaxReturnedMessages)
            .Project(Builders<BsonDocument>.Projection.Include("MessageId"))
            .ToListAsync();

        var result = new TVector<IReceivedNotifyMessage>();
        foreach (var doc in messageDocs)
        {
            var messageId = GetInt32(doc, "MessageId");
            if (messageId <= 0)
            {
                continue;
            }

            await deliveryReceiptStore.MarkDeliveredAsync(input.UserId, messageId);
            result.Add(new TReceivedNotifyMessage
            {
                Id = messageId,
                Flags = 0
            });
        }

        await stateCollection.UpdateOneAsync(
            stateFilter,
            Builders<BsonDocument>.Update
                .Max("LastMaxId", obj.MaxId)
                .Set("UserId", input.UserId)
                .Set("PermAuthKeyId", input.PermAuthKeyId)
                .Set("UpdatedAt", CurrentDate),
            new UpdateOptions { IsUpsert = true });

        return result;
    }

    private static int GetInt32(BsonDocument? doc, string name)
    {
        if (doc == null || !doc.TryGetValue(name, out var value) || value.IsBsonNull)
        {
            return 0;
        }

        return value.BsonType switch
        {
            BsonType.Int32 => value.AsInt32,
            BsonType.Int64 => (int)value.AsInt64,
            BsonType.Double => (int)value.AsDouble,
            _ => 0
        };
    }
}
