
using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.setBotWidgetQueryAnswer" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ] [Bot ] [Anonymous ]
/// </remarks>
public sealed class SetBotWidgetQueryAnswerHandler(
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor,
    ILogger<SetBotWidgetQueryAnswerHandler> logger)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSetBotWidgetQueryAnswer, IBool>
{
    private const string PendingCollection = "pending_widget_queries";

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input, MyTelegram.Schema.Messages.RequestSetBotWidgetQueryAnswer obj)
    {
        if (await queryProcessor.ProcessAsync(new GetUserByIdQuery(input.UserId)) is not { Bot: true })
        {
            RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();
        }

        if (obj.Result is { } result)
        {
            try
            {
                if (new UTF8Encoding(false, true).GetByteCount(result) > 1024)
                {
                    RpcErrors.RpcErrors400.MessageTooLong.ThrowRpcError();
                }
            }
            catch (EncoderFallbackException)
            {
                RpcErrors.RpcErrors400.DataInvalid.ThrowRpcError();
            }
        }

        var collection = mongoDatabase.GetCollection<BsonDocument>(PendingCollection);
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("query_id", obj.QueryId),
            Builders<BsonDocument>.Filter.Eq("bot_id", input.UserId));
        var update = Builders<BsonDocument>.Update
            .Set("success", true)
            .Set("error", string.Empty)
            .Set("result", obj.Result ?? string.Empty)
            .Set("responded_at", DateTime.UtcNow.ToTimestamp());
        var updated = await collection.UpdateOneAsync(filter, update);
        if (updated.MatchedCount == 0)
        {
            logger.LogWarning("Widget query not found: queryId={QueryId} botId={BotId}", obj.QueryId, input.UserId);
            RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
        }

        return new TBoolTrue();
    }
}

