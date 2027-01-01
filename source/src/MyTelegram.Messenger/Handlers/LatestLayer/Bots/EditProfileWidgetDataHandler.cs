using System.Text;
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
    IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestEditProfileWidgetData, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Bots.RequestEditProfileWidgetData obj)
    {
        if (await userAppService.GetAsync(input.UserId) is not { Bot: true })
            RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();
        ValidateUtf8(obj.PublicData);
        if (obj.CacheTime is { } cacheTime &&
            (cacheTime < ProfileWidgetStore.MinPeriod || cacheTime > ProfileWidgetStore.MaxPeriod))
            new RpcError(400, "CACHE_TIME_INVALID").ThrowRpcError();

        var collection = mongoDatabase.GetCollection<BsonDocument>(ProfileWidgetStore.CollectionName);
        var hash = ProfileWidgetStore.Hash(obj.PublicData);
        var update = Builders<BsonDocument>.Update
            .Set("bot_user_id", input.UserId)
            .Set("public_data", string.IsNullOrEmpty(obj.PublicData) ? (BsonValue)BsonNull.Value : new BsonString(obj.PublicData))
            .Set("public_data_hash", hash)
            .Set("public_data_period", obj.CacheTime ?? ProfileWidgetStore.DefaultPeriod)
            .Set("updated_at", DateTime.UtcNow);
        await collection.UpdateOneAsync(
            ProfileWidgetStore.BotFilter(input.UserId),
            update,
            new UpdateOptions { IsUpsert = true });
        return new TBoolTrue();
    }

    private static void ValidateUtf8(string value)
    {
        try
        {
            if (new UTF8Encoding(false, true).GetByteCount(value) > WidgetDataHelper.MaxDataBytes)
                WidgetExtraRpcErrors.InputMediaWidgetDataTooLarge.ThrowRpcError();
        }
        catch (EncoderFallbackException)
        {
            WidgetExtraRpcErrors.InputMediaWidgetDataInvalid.ThrowRpcError();
        }
    }
}
