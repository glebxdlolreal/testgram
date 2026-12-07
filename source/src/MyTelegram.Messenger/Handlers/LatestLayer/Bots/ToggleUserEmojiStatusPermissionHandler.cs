using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;
/// <summary>
/// Allow or prevent a bot from <a href="https://corefork.telegram.org/api/emoji-status#setting-an-emoji-status-from-a-bot">changing our emoji status »</a>
/// Possible errors
/// Code Type Description
/// 400 BOT_INVALID This is not a valid bot.
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.toggleUserEmojiStatusPermission"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ToggleUserEmojiStatusPermissionHandler(
    IMongoDatabase mongoDatabase,
    IBotWriteAccessService botWriteAccessService) : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestToggleUserEmojiStatusPermission, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Bots.RequestToggleUserEmojiStatusPermission obj)
    {
        var botReadModel = await botWriteAccessService.ResolveValidBotAsync(input, obj.Bot);

        var collection = mongoDatabase.GetCollection<BsonDocument>("bot_emoji_status_permissions");
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("BotId", botReadModel.UserId),
            Builders<BsonDocument>.Filter.Eq("UserId", input.UserId)
        );

        var update = Builders<BsonDocument>.Update
            .Set("BotId", botReadModel.UserId)
            .Set("UserId", input.UserId)
            .Set("Enabled", obj.Enabled)
            .Set("UpdatedAt", DateTime.UtcNow);

        await collection.UpdateOneAsync(filter, update, new UpdateOptions { IsUpsert = true });

        return new TBoolTrue();
    }
}
