using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// Clear bot commands for the specified bot scope and language code
/// Possible errors
/// Code Type Description
/// 400 LANG_CODE_INVALID The specified language code is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 USER_BOT_REQUIRED This method can only be called by a bot.
/// 400 USER_ID_INVALID The provided user ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.resetBotCommands"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✖] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class ResetBotCommandsHandler(
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor)
    : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestResetBotCommands, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Bots.RequestResetBotCommands obj)
    {
        var userReadModel = await queryProcessor.ProcessAsync(new GetUserByIdQuery(input.UserId));
        if (userReadModel == null || !userReadModel.Bot || userReadModel.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();
        }

        var langCode = BotCommandScopeHelper.NormalizeLangCode(obj.LangCode);
        if (langCode.Length > 10)
        {
            RpcErrors.RpcErrors400.LangCodeInvalid.ThrowRpcError();
        }

        var (scopeType, peerId, scopeUserId) = BotCommandScopeHelper.ResolveScope(input, obj.Scope);

        var collection = mongoDatabase.GetCollection<BsonDocument>("bot_commands");
        var filter = BotCommandScopeHelper.BuildFilter(input.UserId, scopeType, peerId, scopeUserId, langCode);

        await collection.DeleteOneAsync(filter);

        return new TBoolTrue();
    }
}
