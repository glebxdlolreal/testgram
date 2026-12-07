using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;
/// <summary>
/// Allow the specified bot to send us messages
/// Possible errors
/// Code Type Description
/// 400 BOT_INVALID This is not a valid bot.
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.allowSendMessage"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class AllowSendMessageHandler(
    IBotWriteAccessService botWriteAccessService,
    IBlockCacheAppService blockCacheAppService,
    IPeerSettingsService peerSettingsService,
    IObjectMessageSender objectMessageSender,
    IEventBus eventBus) : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestAllowSendMessage, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Bots.RequestAllowSendMessage obj)
    {
        var botReadModel = await botWriteAccessService.ResolveValidBotAsync(input, obj.Bot);
        var botId = botReadModel.UserId;

        var wasBlocked = await blockCacheAppService.IsBlockedAsync(input.UserId, botId);
        var updates = new TVector<IUpdate>();

        if (wasBlocked)
        {
            await blockCacheAppService.UnblockAsync(input.UserId, botId, PeerType.User, false);
            var (isBlocked, isBlockedMyStoriesFrom) = await blockCacheAppService.GetPeerBlockStateAsync(
                input.UserId, botId, PeerType.User);
            var unblockUpdate = new TUpdatePeerBlocked
            {
                Blocked = isBlocked,
                BlockedMyStoriesFrom = isBlockedMyStoriesFrom,
                PeerId = new TPeerUser { UserId = botId }
            };
            updates.Add(unblockUpdate);

            await objectMessageSender.PushMessageToPeerAsync(
                new Peer(PeerType.User, input.UserId),
                new TUpdates
                {
                    Updates = new TVector<IUpdate>(unblockUpdate),
                    Users = new TVector<IUser>(),
                    Chats = new TVector<IChat>(),
                    Date = CurrentDate,
                    Seq = 0
                },
                input.PermAuthKeyId);

            await peerSettingsService.PushUpdateAsync(
                input.UserId, new Peer(PeerType.User, botId), excludeAuthKeyId: 0, layer: input.Layer);
        }

        var alreadyAllowed = !wasBlocked && await botWriteAccessService.CanSendAsync(input.UserId, botId);
        await botWriteAccessService.GrantAsync(input.UserId, botId);

        if (!alreadyAllowed)
        {
            var action = new TMessageActionBotAllowed { FromRequest = true };
            await eventBus.PublishAsync(new SendWebViewMessageCommandEvent(
                input.UserId,
                input.PermAuthKeyId,
                input.Layer,
                new Peer(PeerType.User, botId),
                string.Empty,
                Random.Shared.NextInt64(),
                SendMessageType.MessageService,
                MessageType.Text,
                MessageActionBytes: action.ToBytes()));
        }

        return new TUpdates
        {
            Updates = updates,
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = CurrentDate,
            Seq = 0
        };
    }
}
