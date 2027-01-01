using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Widgets;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.editProfileWidgetChatData" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ?] [Bot ?] [Anonymous ?]
/// </remarks>
internal sealed class EditProfileWidgetChatDataHandler(
    IUserAppService userAppService,
    IAccessHashHelper2 accessHashHelper,
    IMongoDatabase mongoDatabase,
    IObjectMessageSender objectMessageSender,
    WidgetDataRateLimiter rateLimiter)
    : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestEditProfileWidgetChatData, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Bots.RequestEditProfileWidgetChatData obj)
    {
        if (await userAppService.GetAsync(input.UserId) is not { Bot: true })
            RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();
        var target = obj.UserId as TInputUser;
        if (target == null)
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        await accessHashHelper.CheckAccessHashAsync(input, target!.UserId, target.AccessHash, AccessHashType.User);
        if (await userAppService.GetAsync(target.UserId) is null)
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();

        var (value, _) = WidgetDataHelper.Validate(obj.ChatData);
        if (await rateLimiter.TryAcquireAsync(input.UserId, 0) is { } waitSeconds)
            RpcErrors.RpcErrors420.FloodWaitX.ThrowRpcError(waitSeconds);
        var collection = mongoDatabase.GetCollection<BsonDocument>(ProfileWidgetStore.CollectionName);
        await collection.UpdateOneAsync(
            ProfileWidgetStore.ChatFilter(input.UserId, target.UserId),
            Builders<BsonDocument>.Update
                .Set("bot_user_id", input.UserId)
                .Set("user_id", target.UserId)
                .Set("chat_data", value == null ? (BsonValue)BsonNull.Value : new BsonString(value))
                .Set("updated_at", DateTime.UtcNow),
            new UpdateOptions { IsUpsert = true });

        await objectMessageSender.PushMessageToPeerAsync(
            target.UserId.ToUserPeer(),
            new TUpdates
            {
                Updates = new TVector<IUpdate>(new TUpdateBotProfileWidgetData
                {
                    BotId = input.UserId,
                    ChatData = value ?? string.Empty
                }),
                Chats = new TVector<IChat>(),
                Users = new TVector<IUser>(),
                Date = CurrentDate,
                Seq = 0
            },
            excludeAuthKeyId: input.PermAuthKeyId);
        return new TBoolTrue();
    }
}
