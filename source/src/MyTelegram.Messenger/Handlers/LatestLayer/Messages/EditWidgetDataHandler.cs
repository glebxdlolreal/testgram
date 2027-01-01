
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Widgets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.editWidgetData" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ] [Bot ] [Anonymous ]
/// </remarks>
public sealed class EditWidgetDataHandler(
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor,
    WidgetDataRateLimiter rateLimiter)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestEditWidgetData, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input, MyTelegram.Schema.Messages.RequestEditWidgetData obj)
    {
        if (await queryProcessor.ProcessAsync(new GetUserByIdQuery(input.UserId)) is not { Bot: true })
        {
            RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();
        }

        if (obj.WidgetId <= 0)
        {
            WidgetExtraRpcErrors.WidgetIdInvalid.ThrowRpcError();
        }

        var (value, hash) = WidgetDataHelper.Validate(obj.PublicData);
        if (await rateLimiter.TryAcquireAsync(input.UserId, obj.WidgetId) is { } waitSeconds)
            RpcErrors.RpcErrors420.FloodWaitX.ThrowRpcError(waitSeconds);

        var collection = mongoDatabase.GetCollection<BsonDocument>(WidgetDataHelper.SharedWidgetsCollection);
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("_id", obj.WidgetId),
            Builders<BsonDocument>.Filter.Eq("bot_user_id", input.UserId));
        var update = Builders<BsonDocument>.Update
            .Set("public_data", value == null ? (BsonValue)BsonNull.Value : new BsonString(value))
            .Set("public_data_hash", hash.HasValue ? (BsonValue)new BsonInt64(hash.Value) : BsonNull.Value)
            .Set("updated_at", DateTime.UtcNow);
        if (obj.CacheTime is { } period)
        {
            update = update.Set("public_data_period", Math.Clamp(period,
                WidgetDataHelper.MinPeriod, WidgetDataHelper.MaxPeriod));
        }

        var result = await collection.UpdateOneAsync(filter, update);
        if (result.MatchedCount == 0)
        {
            WidgetExtraRpcErrors.WidgetIdInvalid.ThrowRpcError();
        }

        return new TBoolTrue();
    }
}

