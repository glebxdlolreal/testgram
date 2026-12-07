using MongoDB.Bson;
using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Obtain information about a <a href="https://corefork.telegram.org/api/bots/webapps#direct-link-mini-apps">direct link Mini App</a>
/// Possible errors
/// Code Type Description
/// 400 BOT_APP_BOT_INVALID The bot_id passed in the inputBotAppShortName constructor is invalid.
/// 400 BOT_APP_INVALID The specified bot app is invalid.
/// 400 BOT_APP_SHORTNAME_INVALID The specified bot app short name is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getBotApp"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetBotAppHandler(
    IBotAppStore botAppStore,
    IUserAppService userAppService,
    IAccessHashHelper2 accessHashHelper,
    IBotWriteAccessService botWriteAccessService) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetBotApp, MyTelegram.Schema.Messages.IBotApp>
{
    protected override async Task<MyTelegram.Schema.Messages.IBotApp> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestGetBotApp obj)
    {
        if (obj.App is TInputBotAppShortName shortNameInput)
        {
            if (string.IsNullOrEmpty(shortNameInput.ShortName))
            {
                RpcErrors.RpcErrors400.BotAppShortnameInvalid.ThrowRpcError();
            }

            long? resolvedBotId = shortNameInput.BotId switch
            {
                TInputUser u => u.UserId,
                TInputUserFromMessage ufm => ufm.UserId,
                _ => null
            };
            if (resolvedBotId == null)
            {
                RpcErrors.RpcErrors400.BotAppBotInvalid.ThrowRpcError();
            }

            if (shortNameInput.BotId is TInputUser inputUser)
            {
                await accessHashHelper.CheckAccessHashAsync(input, inputUser.UserId, inputUser.AccessHash);
            }

            var bot = await userAppService.GetAsync(resolvedBotId);
            if (bot == null || !bot.Bot || bot.IsDeleted == true)
            {
                RpcErrors.RpcErrors400.BotAppBotInvalid.ThrowRpcError();
            }
        }

        var lookup = await botAppStore.ResolveAsync(obj.App, ResolveBotId);
        if (lookup == null)
        {
            RpcErrors.RpcErrors400.BotAppInvalid.ThrowRpcError();
        }

        var document = lookup!.Value.Document;
        var hash = document.TryGetValue("hash", out var hashValue) && hashValue.BsonType == BsonType.Int64
            ? hashValue.AsInt64
            : 0;

        var requestWriteAccess = document.TryGetValue("request_write_access", out var write) && write.IsBoolean &&
                                 write.AsBoolean &&
                                 !await botWriteAccessService.CanSendAsync(input.UserId, lookup.Value.BotId);
        var inactive = document.TryGetValue("inactive", out var inactiveVal) && inactiveVal.IsBoolean && inactiveVal.AsBoolean;
        var hasSettings = document.TryGetValue("has_settings", out var settingsVal) && settingsVal.IsBoolean && settingsVal.AsBoolean;

        if (obj.Hash != 0 && obj.Hash == hash)
        {
            return new MyTelegram.Schema.Messages.TBotApp
            {
                App = new TBotAppNotModified(),
                Inactive = inactive,
                RequestWriteAccess = requestWriteAccess,
                HasSettings = hasSettings
            };
        }

        return new MyTelegram.Schema.Messages.TBotApp
        {
            App = botAppStore.ToBotApp(document),
            Inactive = inactive,
            RequestWriteAccess = requestWriteAccess,
            HasSettings = hasSettings
        };
    }

    private static long? ResolveBotId(IInputUser inputUser)
    {
        return inputUser switch
        {
            TInputUser user => user.UserId,
            TInputUserFromMessage ufm => ufm.UserId,
            _ => null
        };
    }
}
