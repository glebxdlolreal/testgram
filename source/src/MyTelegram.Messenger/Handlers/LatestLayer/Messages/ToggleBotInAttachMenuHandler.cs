using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Enable or disable <a href="https://corefork.telegram.org/api/bots/attach">web bot attachment menu »</a>
/// Possible errors
/// Code Type Description
/// 400 BOT_INVALID This is not a valid bot.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.toggleBotInAttachMenu"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ToggleBotInAttachMenuHandler(
    IBotWriteAccessService botWriteAccessService,
    IAttachMenuBotStore attachMenuBotStore,
    IObjectMessageSender objectMessageSender,
    IEventBus eventBus) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestToggleBotInAttachMenu, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestToggleBotInAttachMenu obj)
    {
        var botReadModel = await botWriteAccessService.ResolveValidBotAsync(input, obj.Bot);
        var botId = botReadModel.UserId;

        var alreadyAllowed = obj.Enabled && obj.WriteAllowed &&
                             await botWriteAccessService.CanSendAsync(input.UserId, botId);

        await attachMenuBotStore.SetEnabledAsync(input.UserId, botId, obj.Enabled, obj.WriteAllowed);

        if (obj.Enabled && obj.WriteAllowed)
        {
            await botWriteAccessService.GrantAsync(input.UserId, botId);
            if (!alreadyAllowed)
            {
                var action = new TMessageActionBotAllowed { AttachMenu = true };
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
        }

        // Other sessions of this user need to refetch the menu.
        await objectMessageSender.PushMessageToPeerAsync(
            new Peer(PeerType.User, input.UserId),
            new TUpdates
            {
                Updates = new TVector<IUpdate>(new TUpdateAttachMenuBots()),
                Users = new TVector<IUser>(),
                Chats = new TVector<IChat>(),
                Date = CurrentDate,
                Seq = 0
            });

        return new TBoolTrue();
    }
}
