using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>
/// Unified write-access ledger between users and bots across <c>bots.canSendMessage</c>,
/// <c>bots.allowSendMessage</c>, <c>messages.requestAppWebView(write_allowed)</c>,
/// <c>messages.toggleBotInAttachMenu(write_allowed)</c>, and <c>messages.acceptUrlAuth(write_allowed)</c>.
/// See https://corefork.telegram.org/api/web-events#web-app-request-write-access
/// </summary>
public interface IBotWriteAccessService
{
    /// <summary>
    /// Returns true if <paramref name="botId"/> is currently allowed to send private messages to
    /// <paramref name="userId"/>: false when the user blocked the bot; otherwise true when the user
    /// granted write access (via any flow) or already has a dialog with the bot.
    /// </summary>
    Task<bool> CanSendAsync(long userId, long botId);

    /// <summary>Records explicit write-access permission for <paramref name="botId"/> to message <paramref name="userId"/>.</summary>
    Task GrantAsync(long userId, long botId);

    Task CheckAccessAsync(long botId, long userId);

    /// <summary>
    /// Resolves a bot <see cref="IInputUser"/>, checks its access hash, verifies that it is a valid
    /// non-deleted bot, and returns the bot read model; otherwise throws <c>400 BOT_INVALID</c>.
    /// </summary>
    Task<IUserReadModel> ResolveValidBotAsync(IRequestInput input, IInputUser inputUser);
}

public class BotWriteAccessService(
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor,
    IAccessHashHelper2 accessHashHelper,
    IBlockCacheAppService blockCacheAppService) : IBotWriteAccessService, ITransientDependency
{
    public const string CollectionName = "bot_allowed_users";
    private const string LegacyUrlAuthWriteAccessCollection = "bot-url-auth-write-access";
    private const string AttachMenuCollection = "attach_menu_bots";
    private const string DialogCollection = "eventflow-dialogreadmodel";

    public async Task<bool> CanSendAsync(long userId, long botId)
    {
        // A blocked bot can never message the user until unblocked.
        if (await blockCacheAppService.IsBlockedAsync(userId, botId))
        {
            return false;
        }

        // 1. Unified explicit grant table (allowSendMessage, requestAppWebView, attachMenu, urlAuth).
        var allowedDoc = await mongoDatabase.GetCollection<BsonDocument>(CollectionName)
            .Find(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("BotId", botId),
                Builders<BsonDocument>.Filter.Eq("UserId", userId)))
            .FirstOrDefaultAsync();
        if (allowedDoc != null && allowedDoc.TryGetValue("Allowed", out var allowedVal) &&
            allowedVal.IsBoolean && allowedVal.AsBoolean)
        {
            return true;
        }

        // 2. Legacy UrlAuth write-access table (for records persisted before unification).
        var legacyUrlAuth = await mongoDatabase.GetCollection<BsonDocument>(LegacyUrlAuthWriteAccessCollection)
            .Find(Builders<BsonDocument>.Filter.Eq("_id", $"{userId}:{botId}"))
            .AnyAsync();
        if (legacyUrlAuth)
        {
            return true;
        }

        // 3. Attachment menu with write_allowed=true.
        var attachEntry = await mongoDatabase.GetCollection<BsonDocument>(AttachMenuCollection)
            .Find(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("user_id", userId),
                Builders<BsonDocument>.Filter.Eq("bot_id", botId),
                Builders<BsonDocument>.Filter.Eq("write_allowed", true)))
            .AnyAsync();
        if (attachEntry)
        {
            return true;
        }

        // 4. Existing active dialog between user and bot (e.g., user already started or messaged the bot).
        var dialogId = DialogId.Create(userId, PeerType.User, botId).Value;
        var hasDialog = await mongoDatabase.GetCollection<BsonDocument>(DialogCollection)
            .Find(Builders<BsonDocument>.Filter.Eq("_id", dialogId))
            .AnyAsync();
        return hasDialog;
    }

    public async Task GrantAsync(long userId, long botId)
    {
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("BotId", botId),
            Builders<BsonDocument>.Filter.Eq("UserId", userId));

        var update = Builders<BsonDocument>.Update
            .Set("BotId", botId)
            .Set("UserId", userId)
            .Set("Allowed", true)
            .Set("UpdatedAt", DateTime.UtcNow);

        await mongoDatabase.GetCollection<BsonDocument>(CollectionName)
            .UpdateOneAsync(filter, update, new UpdateOptions { IsUpsert = true });
    }

    public Task CheckAccessAsync(long botId, long userId) => BotCommunication.CheckAccessAsync(mongoDatabase, botId, userId);

    public async Task<IUserReadModel> ResolveValidBotAsync(IRequestInput input, IInputUser inputUser)
    {
        long botId;
        switch (inputUser)
        {
            case TInputUser u:
                await accessHashHelper.CheckAccessHashAsync(input, u.UserId, u.AccessHash);
                botId = u.UserId;
                break;
            case TInputUserFromMessage ufm:
                botId = ufm.UserId;
                break;
            default:
                RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
                return null!;
        }

        var botReadModel = await queryProcessor.ProcessAsync(new GetUserByIdQuery(botId));
        if (botReadModel == null || !botReadModel.Bot || botReadModel.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        }

        await CheckAccessAsync(botId, input.UserId);
        return botReadModel!;
    }
}
