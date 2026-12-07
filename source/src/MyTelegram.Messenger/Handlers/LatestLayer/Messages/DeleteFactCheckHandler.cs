using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Delete a <a href="https://corefork.telegram.org/api/factcheck">fact-check</a> from a message. Can only be used by independent fact-checkers as specified by the <a href="https://corefork.telegram.org/api/config#can-edit-factcheck">appConfig.can_edit_factcheck</a> configuration flag.
/// Possible errors
/// Code Type Description
/// 400 BOT_METHOD_INVALID This method can't be used by a bot.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 403 CHAT_ACTION_FORBIDDEN You cannot execute this action.
/// 400 MESSAGE_ID_INVALID The provided message id is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.deleteFactCheck"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class DeleteFactCheckHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IChannelAppService channelAppService,
    IQueryProcessor queryProcessor,
    IFactCheckService factCheckService,
    IFactCheckUpdatePublisher factCheckUpdatePublisher,
    IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestDeleteFactCheck, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestDeleteFactCheck obj)
    {
        if (peerHelper.IsBotUser(input.UserId))
        {
            RpcErrors.RpcErrors400.BotMethodInvalid.ThrowRpcError();
        }

        if (!await factCheckService.CanEditFactCheckAsync(input.UserId))
        {
            RpcErrors.RpcErrors403.ChatActionForbidden.ThrowRpcError();
        }

        await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerType != PeerType.Channel)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var channel = await channelAppService.GetAsync((long?)peer!.PeerId);
        if (channel == null || !channel.Broadcast || channel.IsMonoforum)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (channel!.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        var member = await queryProcessor.ProcessAsync(
            new GetChannelMemberByUserIdQuery(channel.ChannelId, input.UserId));
        if (member is { Kicked: true })
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        if (string.IsNullOrEmpty(channel.UserName) &&
            member is not { Left: false, Kicked: false } &&
            channel.CreatorId != input.UserId)
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        if (obj.MsgId <= 0)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var messageReadModel = await queryProcessor.ProcessAsync(
            new GetMessageByIdQuery(MessageId.Create(channel.ChannelId, obj.MsgId).Value));
        if (messageReadModel == null || messageReadModel.SendMessageType == SendMessageType.MessageService)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var deleted = await FactCheckHelper.DeleteAsync(mongoDatabase, channel.ChannelId, obj.MsgId);
        if (!deleted)
        {
            // Idempotent delete: no fact-check existed, so avoid allocating a phantom PTS or push.
            return new TUpdates
            {
                Updates = [],
                Users = [],
                Chats = [],
                Date = CurrentDate,
                Seq = 0,
            };
        }

        return await factCheckUpdatePublisher.PublishChannelFactCheckUpdateAsync(
            input,
            channel,
            messageReadModel!,
            factCheck: null,
            CurrentDate);
    }
}
