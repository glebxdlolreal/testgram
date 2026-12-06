using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Messaging;

namespace MyTelegram.Messenger.Services.StarGifts;

public interface IStarGiftMessageService
{
    /// <summary>
    /// Rewrites the action of every stored copy of a gift's service message (recipient and sender) and
    /// lets the query server push the change as <c>updateEditMessage</c>.
    /// </summary>
    Task UpdateActionAsync(SavedStarGiftDocument gift, Func<IMessageAction, IMessageAction?> mutate);

    /// <summary>Rewrites one specific service message.</summary>
    Task UpdateActionAsync(long ownerPeerId, int messageId, Func<IMessageAction, IMessageAction?> mutate);

    /// <summary>
    /// Marks the current request so that the RPC result produced for the service message it sends is
    /// wrapped into <c>payments.paymentResult</c> (needed when the message is created by a
    /// <c>payments.sendStarsForm</c> call: clients take the new message out of that result).
    /// </summary>
    Task ExpectPaymentResultAsync(IRequestInput input);
}

/// <summary>
/// A pending reshaping of an RPC result, keyed by the request's <c>req_msg_id</c> and user.
/// Stored in Mongo because the result is produced by the query server, not the process that handled
/// the request. Expires on its own through a TTL index.
/// </summary>
public sealed class RpcResultShapeDocument
{
    [BsonId] public string Id { get; set; } = "";
    public string Shape { get; set; } = "";
    public DateTime CreatedAt { get; set; }

    public const string CollectionName = "rpc-result-shapes";
    public const string PaymentResult = "payment_result";

    public static string Key(long reqMsgId, long userId) => $"{userId}:{reqMsgId}";

    private static bool _indexed;

    public static async Task EnsureIndexAsync(IMongoCollection<RpcResultShapeDocument> col)
    {
        if (_indexed) return;
        await col.Indexes.CreateOneAsync(new CreateIndexModel<RpcResultShapeDocument>(
            Builders<RpcResultShapeDocument>.IndexKeys.Ascending(d => d.CreatedAt),
            new CreateIndexOptions { ExpireAfter = TimeSpan.FromMinutes(5) }));
        _indexed = true;
    }

    /// <summary>Consumes the shape registered for a request, if any.</summary>
    public static async Task<string?> TakeAsync(IMongoDatabase db, long reqMsgId, long userId)
    {
        if (reqMsgId == 0) return null;
        var doc = await db.GetCollection<RpcResultShapeDocument>(CollectionName)
            .FindOneAndDeleteAsync(d => d.Id == Key(reqMsgId, userId));
        return doc?.Shape;
    }
}

/// <inheritdoc cref="IStarGiftMessageService"/>
public sealed class StarGiftMessageService(
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor,
    ICommandBus commandBus,
    ILogger<StarGiftMessageService> logger) : IStarGiftMessageService, ITransientDependency
{
    public async Task UpdateActionAsync(SavedStarGiftDocument gift, Func<IMessageAction, IMessageAction?> mutate)
    {
        if (gift.MessageId > 0)
        {
            var owner = gift.OwnerChannelId > 0 ? gift.OwnerChannelId : gift.OwnerUserId;
            await UpdateActionAsync(owner, gift.MessageId, mutate);
        }

        if (gift.SenderMessageId > 0 && gift.SenderMessageOwnerId > 0 &&
            !(gift.SenderMessageOwnerId == gift.OwnerUserId && gift.SenderMessageId == gift.MessageId))
        {
            await UpdateActionAsync(gift.SenderMessageOwnerId, gift.SenderMessageId, mutate);
        }
    }

    public Task UpdateActionAsync(long ownerPeerId, int messageId, Func<IMessageAction, IMessageAction?> mutate) =>
        StarGiftMessageEdits.UpdateAsync(queryProcessor, commandBus, logger, ownerPeerId, messageId, mutate);

    public async Task ExpectPaymentResultAsync(IRequestInput input)
    {
        if (input.ReqMsgId == 0) return;
        var col = mongoDatabase.GetCollection<RpcResultShapeDocument>(RpcResultShapeDocument.CollectionName);
        await RpcResultShapeDocument.EnsureIndexAsync(col);
        var key = RpcResultShapeDocument.Key(input.ReqMsgId, input.UserId);
        await col.ReplaceOneAsync(d => d.Id == key,
            new RpcResultShapeDocument { Id = key, Shape = RpcResultShapeDocument.PaymentResult, CreatedAt = DateTime.UtcNow },
            new ReplaceOptions { IsUpsert = true });
    }
}

/// <summary>Publishes the edit of one gift service message; shared by the command and query servers.</summary>
public static class StarGiftMessageEdits
{
    public static async Task UpdateAsync(IQueryProcessor queryProcessor, ICommandBus commandBus, ILogger logger,
        long ownerPeerId, int messageId, Func<IMessageAction, IMessageAction?> mutate)
    {
        if (ownerPeerId == 0 || messageId <= 0) return;

        var id = MessageId.Create(ownerPeerId, messageId);
        var message = await queryProcessor.ProcessAsync(new GetMessageByIdQuery(id.Value));
        if (message?.MessageAction == null) return;

        var updated = mutate(message.MessageAction);
        if (updated == null) return;

        try
        {
            await commandBus.PublishAsync(new UpdateServiceMessageActionCommand(id, RequestInfo.Empty with
            {
                UserId = ownerPeerId,
                RequestId = Guid.NewGuid(),
                Layer = MyTelegramConsts.Layer,
                Date = DateTime.UtcNow.ToTimestamp()
            }, updated));
        }
        catch (Exception ex)
        {
            // A message that exists only in the read model (no aggregate) cannot be edited; the gift
            // itself is still updated, only the old bubble keeps its previous look.
            logger.LogWarning(ex, "Could not update gift service message {Owner}/{MessageId}", ownerPeerId, messageId);
        }
    }
}
