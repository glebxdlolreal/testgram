using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// Obtain a list of bot commands for the specified bot scope and language code
/// Possible errors
/// Code Type Description
/// 400 LANG_CODE_INVALID The specified language code is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 USER_BOT_REQUIRED This method can only be called by a bot.
/// 400 USER_ID_INVALID The provided user ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.getBotCommands"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✖] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class GetBotCommandsHandler(
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor)
    : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestGetBotCommands, TVector<MyTelegram.Schema.IBotCommand>>
{
    protected override async Task<TVector<MyTelegram.Schema.IBotCommand>> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Bots.RequestGetBotCommands obj)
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

        var doc = await collection.Find(filter).FirstOrDefaultAsync();

        var commands = new TVector<IBotCommand>();
        if (doc != null && doc.TryGetValue("Commands", out var cmdsVal) && cmdsVal.IsBsonArray)
        {
            foreach (var cmdBson in cmdsVal.AsBsonArray)
            {
                if (cmdBson.IsBsonDocument)
                {
                    var cmdDoc = cmdBson.AsBsonDocument;
                    commands.Add(new TBotCommand
                    {
                        Command = cmdDoc.GetValue("Command", string.Empty).AsString,
                        Description = cmdDoc.GetValue("Description", string.Empty).AsString
                    });
                }
            }
        }

        return commands;
    }
}
