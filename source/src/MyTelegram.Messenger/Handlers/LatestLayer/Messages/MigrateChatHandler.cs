namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Turn a <a href="https://corefork.telegram.org/api/channel#migration">basic group into a supergroup</a>.
/// Possible errors
/// Code Type Description
/// 400 CHANNELS_TOO_MUCH You have joined too many channels/supergroups.
/// 403 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 500 CHAT_INVALID Invalid chat.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.migrateChat"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// Basic groups in Testgram are already stored as megagroups (see <see cref="CreateChatHandler"/>),
/// so migrating validates creator ownership and returns an update containing the existing supergroup.
/// </remarks>
internal sealed class MigrateChatHandler(
    IChannelAppService channelAppService,
    IChatConverterService chatConverterService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestMigrateChat, MyTelegram.Schema.IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestMigrateChat obj)
    {
        if (obj.ChatId <= 0)
        {
            RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
        }

        var channelReadModel = await channelAppService.GetAsync((long?)obj.ChatId);
        if (channelReadModel == null || channelReadModel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
        }

        if (channelReadModel!.CreatorId != input.UserId)
        {
            RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();
        }

        var channel = await chatConverterService.GetChannelAsync(
            input,
            obj.ChatId,
            false,
            false,
            input.Layer);

        return new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateChannel { ChannelId = obj.ChatId }),
            Chats = new TVector<IChat>(channel),
            Users = new TVector<IUser>(),
            Date = CurrentDate
        };
    }
}
