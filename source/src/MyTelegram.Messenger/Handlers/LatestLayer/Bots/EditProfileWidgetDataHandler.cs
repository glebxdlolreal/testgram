using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Widgets;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.editProfileWidgetData" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ?] [Bot ?] [Anonymous ?]
/// </remarks>
internal sealed class EditProfileWidgetDataHandler(
    IUserAppService userAppService,
    IMongoDatabase mongoDatabase,
    WidgetDataRateLimiter rateLimiter)
    : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestEditProfileWidgetData, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Bots.RequestEditProfileWidgetData obj)
    {
        if (await userAppService.GetAsync(input.UserId) is not { Bot: true })
            RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();
        WidgetDataHelper.Validate(obj.PublicData);
        if (await rateLimiter.TryAcquireAsync(input.UserId, 0) is { } waitSeconds)
            RpcErrors.RpcErrors420.FloodWaitX.ThrowRpcError(waitSeconds);

        var collection = mongoDatabase.GetCollection<BsonDocument>(ProfileWidgetStore.CollectionName);
        var hash = ProfileWidgetStore.Hash(obj.PublicData);
        var update = Builders<BsonDocument>.Update
            .Set("bot_user_id", input.UserId)
            .Set("public_data", string.IsNullOrEmpty(obj.PublicData) ? (BsonValue)BsonNull.Value : new BsonString(obj.PublicData))
            .Set("public_data_hash", hash)
            .Set("updated_at", DateTime.UtcNow);
        if (obj.CacheTime is { } period)
            update = update.Set("public_data_period", Math.Clamp(period,
                ProfileWidgetStore.MinPeriod, ProfileWidgetStore.MaxPeriod));
        else
            update = update.SetOnInsert("public_data_period", ProfileWidgetStore.DefaultPeriod);
        await collection.UpdateOneAsync(
            ProfileWidgetStore.BotFilter(input.UserId),
            update,
            new UpdateOptions { IsUpsert = true });
        return new TBoolTrue();
    }
}
