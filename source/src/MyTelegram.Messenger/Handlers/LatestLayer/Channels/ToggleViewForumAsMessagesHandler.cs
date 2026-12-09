using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Users may choose to display messages from all topics of a <a href="https://corefork.telegram.org/api/forum">forum</a> as if they were sent to a normal group, using a "View as messages" setting in the local client: this setting only affects the current account, and is synced to other logged in sessions using this method.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.toggleViewForumAsMessages"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ToggleViewForumAsMessagesHandler(
    IChannelInputResolver channelInputResolver,
    IChannelAppService channelAppService,
    ICommandBus commandBus,
    IObjectMessageSender objectMessageSender)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestToggleViewForumAsMessages, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestToggleViewForumAsMessages obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        var channelReadModel = await channelAppService.GetAsync((long?)channelId);
        if (channelReadModel == null || channelReadModel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        }

        var peer = new Peer(PeerType.Channel, channelId);
        var dialogId = DialogId.Create(input.UserId, PeerType.Channel, channelId);
        var command = new ToggleViewForumAsMessagesCommand(
            dialogId,
            input.ToRequestInfo(),
            input.UserId,
            peer,
            obj.Enabled);
        await commandBus.PublishAsync(command);

        var updateObj = new TUpdateChannelViewForumAsMessages
        {
            ChannelId = channelId,
            Enabled = obj.Enabled
        };

        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate> { updateObj },
            Chats = new TVector<IChat>(),
            Users = new TVector<IUser>(),
            Date = CurrentDate,
            Seq = 0
        };

        // Sync setting to the caller's other logged-in sessions.
        await objectMessageSender.PushMessageToPeerAsync(
            new Peer(PeerType.User, input.UserId),
            updates,
            excludeAuthKeyId: input.PermAuthKeyId);

        return updates;
    }
}
