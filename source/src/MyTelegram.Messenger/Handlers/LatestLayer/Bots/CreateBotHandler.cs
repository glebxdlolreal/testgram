using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Premium;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// Create a managed bot (used during <a href="https://corefork.telegram.org/api/bots/buttons#requesting-a-managed-bot">requestPeerTypeCreateBot</a>
/// / <a href="https://corefork.telegram.org/api/web-events#web-app-request-chat">web_app_request_chat</a>).
/// Possible errors
/// Code Type Description
/// 400 BOT_CREATE_LIMIT_EXCEEDED You have reached the maximum number of bots.
/// 400 BOT_INVALID This is not a valid manager bot.
/// 400 USERNAME_INVALID The provided username is not valid.
/// 400 USERNAME_OCCUPIED The provided username is already occupied.
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.createBot"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed partial class CreateBotHandler(
    IMongoDatabase mongoDatabase,
    IUserAppService userAppService,
    IBotWriteAccessService botWriteAccessService,
    IBotFatherBotService botFatherBotService,
    IUserConverterService userConverterService,
    IEventBus eventBus,
    IPremiumLimitResolver? premiumLimitResolver = null,
    IAppConfigHelper? appConfigHelper = null) : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestCreateBot, MyTelegram.Schema.IUser>
{
    private const int DefaultBotLimit = 20;
    private const int PremiumBotLimit = 40;

    [GeneratedRegex("^[a-zA-Z][a-zA-Z0-9_]{3,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidUsernameRegex();

    protected override async Task<MyTelegram.Schema.IUser> HandleCoreAsync(
        IRequestInput input, MyTelegram.Schema.Bots.RequestCreateBot obj)
    {
        var managerBot = await botWriteAccessService.ResolveValidBotAsync(input, obj.ManagerId);
        var manager = await userConverterService.GetUserAsync(input, managerBot.UserId);
        if (manager is not TUser { BotCanManageBots: true }) RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();

        var name = obj.Name?.Trim() ?? string.Empty;
        if (name.Length is < 1 or > 64)
        {
            RpcErrors.RpcErrors400.FirstnameInvalid.ThrowRpcError();
        }

        var username = (obj.Username ?? string.Empty).Trim().TrimStart('@');
        var allowedSuffixes = appConfigHelper?.GetStringListValue("bot_allowed_suffixes");
        if (allowedSuffixes == null || allowedSuffixes.Count == 0)
        {
            allowedSuffixes = ["bot"];
        }
        if (!ValidUsernameRegex().IsMatch(username) ||
            !allowedSuffixes.Any(s => username.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
        {
            RpcErrors.RpcErrors400.UsernameInvalid.ThrowRpcError();
        }

        var owner = await userAppService.GetAsync(input.UserId);
        if (owner == null || owner.Bot || owner.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        var limit = premiumLimitResolver != null
            ? await premiumLimitResolver.GetLimitAsync(input.UserId, PremiumLimit.BotsCreate)
            : (owner!.Premium
                ? (appConfigHelper?.GetInt32Value("bots_create_limit_premium", PremiumBotLimit) ?? PremiumBotLimit)
                : (appConfigHelper?.GetInt32Value("bots_create_limit_default", DefaultBotLimit) ?? DefaultBotLimit));
        var ownedCount = await mongoDatabase.GetCollection<BsonDocument>("bot-owners")
            .CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("OwnerId", input.UserId));
        if (ownedCount >= limit)
        {
            WebEventsExtraRpcErrors.BotCreateLimitExceeded.ThrowRpcError();
        }

        var usernameTaken = await mongoDatabase.GetCollection<BsonDocument>("eventflow-usernamereadmodel")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", $"username-{username.ToLowerInvariant()}"))
            .AnyAsync();
        if (usernameTaken)
        {
            RpcErrors.RpcErrors400.UsernameOccupied.ThrowRpcError();
        }

        var newBotId = await botFatherBotService.CreateManagedBotAsync(
            input.UserId, managerBot.UserId, name, username);

        userAppService.InvalidateCache(newBotId);
        await eventBus.PublishAsync(new BotUserChangedEvent(newBotId));

        var createdBot = await userAppService.GetAsync(newBotId);
        if (createdBot == null)
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        }

        return userConverterService.ToUser(input, createdBot!);
    }
}
