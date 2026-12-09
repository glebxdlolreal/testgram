using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Schema.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// Export (and optionally revoke/regenerate) the API token of a managed bot.
/// Only the manager bot that created/manages the target bot may invoke this method.
/// Possible errors:
/// 400 USER_BOT_REQUIRED This method can only be called by a bot.
/// 400 BOT_INVALID This is not a valid managed bot.
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.exportBotToken"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✖] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class ExportBotTokenHandler(
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor,
    IAccessHashHelper2 accessHashHelper)
    : RpcResultObjectHandler<RequestExportBotToken, IExportedBotToken>
{
    private const string BotStateCollection = "botfather-bot-state";

    protected override async Task<IExportedBotToken> HandleCoreAsync(
        IRequestInput input,
        RequestExportBotToken obj)
    {
        var caller = await queryProcessor.ProcessAsync(new GetUserByIdQuery(input.UserId));
        if (caller is not { Bot: true } || caller.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();
        }

        long targetBotId;
        switch (obj.Bot)
        {
            case TInputUser inputUser:
                await accessHashHelper.CheckAccessHashAsync(input, inputUser);
                targetBotId = inputUser.UserId;
                break;
            default:
                RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
                return null!;
        }

        var targetBot = await queryProcessor.ProcessAsync(new GetUserByIdQuery(targetBotId));
        if (targetBot is not { Bot: true } || targetBot.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        }

        var collection = mongoDatabase.GetCollection<BsonDocument>(BotStateCollection);
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("BotUserId", targetBotId),
            Builders<BsonDocument>.Filter.Eq("ManagerBotId", input.UserId));

        if (obj.Revoke)
        {
            var newToken = FormatBotToken(targetBotId);
            var updated = await collection.FindOneAndUpdateAsync(
                filter,
                Builders<BsonDocument>.Update.Set("Token", newToken),
                new FindOneAndUpdateOptions<BsonDocument>
                {
                    ReturnDocument = ReturnDocument.After
                });

            if (updated == null)
            {
                RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
                return null!;
            }

            return new TExportedBotToken { Token = newToken };
        }

        var stateDoc = await collection.Find(filter).FirstOrDefaultAsync();
        if (stateDoc == null)
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
            return null!;
        }

        var token = stateDoc.TryGetValue("Token", out var tokenVal) && tokenVal.IsString
            ? tokenVal.AsString
            : string.Empty;

        if (string.IsNullOrEmpty(token))
        {
            token = FormatBotToken(targetBotId);
            await collection.UpdateOneAsync(filter, Builders<BsonDocument>.Update.Set("Token", token));
        }

        return new TExportedBotToken { Token = token };
    }

    internal static string FormatBotToken(long botUserId)
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        var secret = Convert.ToBase64String(bytes).Replace("+", "-").Replace("/", "_").Replace("=", "");
        return $"{botUserId}:{secret}";
    }
}
