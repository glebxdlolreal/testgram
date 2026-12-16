using MongoDB.Driver;
using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.setBotSettings" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ?] [Bot ?] [Anonymous ?]
/// </remarks>
internal sealed class SetBotSettingsHandler(IMongoDatabase database, IAccessHashHelper2 hashes, IFromMessagePeerResolver contexts,
    IUserConverterService users) : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestSetBotSettings, MyTelegram.Schema.IUser>
{
    protected override async Task<MyTelegram.Schema.IUser> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Bots.RequestSetBotSettings obj)
    {
        long botId;
        switch (obj.Bot)
        {
            case TInputUser bot:
                await hashes.CheckAccessHashAsync(input, bot);
                botId = bot.UserId;
                break;
            case TInputUserFromMessage bot:
                botId = await contexts.ResolveUserIdAsync(input, bot.Peer, bot.MsgId, bot.UserId);
                break;
            default:
                RpcErrors.RpcErrors400.UserBotInvalid.ThrowRpcError();
                return null!;
        }
        if ((obj.CalculateFlags() & ~(1 | (1 << 3) | (1 << 8) | (1 << 9) | (1 << 10) | (1 << 11) | (1 << 12) | (1 << 13) | (1 << 14))) != 0)
            new RpcError(400, "BOT_SETTINGS_INVALID").ThrowRpcError();
        await BotForumSettings.SetAsync(database, input.UserId, botId, obj.ForumView, obj.ForumCanManageTopics, obj.ForumSidebar,
            obj.Guestchat, obj.BotToBotCommunicationMode, obj.InlineGeo, obj.CanManageBots, obj.Guard);
        return await users.GetUserAsync(input, botId);
    }
}
