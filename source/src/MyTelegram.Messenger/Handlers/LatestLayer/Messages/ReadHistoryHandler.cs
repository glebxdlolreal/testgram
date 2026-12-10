using RequestReadHistory = MyTelegram.Schema.Messages.RequestReadHistory;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Marks message history as read.
/// Possible errors
/// Code Type Description
/// 400 BUSINESS_CONNECTION_INVALID The <code>connection_id</code> passed to the wrapping <a href="https://corefork.telegram.org/api/business">invokeWithBusinessConnection</a> call is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.readHistory"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ReadHistoryHandler(ICommandBus commandBus, IPeerHelper peerHelper, IQueryProcessor queryProcessor, IPtsHelper ptsHelper) : RpcResultObjectHandler<RequestReadHistory, Schema.Messages.IAffectedMessages>
{
    protected override async Task<IAffectedMessages> HandleCoreAsync(IRequestInput input, RequestReadHistory obj)
    {
        var userId = input.UserId;
        var peer = peerHelper.GetPeer(obj.Peer, userId);

        if (obj.MaxId < 0)
        {
            return await NotAffectedAsync(userId);
        }

        // Channels and supergroups are read with channels.readHistory; Telegram refuses a channel peer here.
        if (peer.PeerType == PeerType.Channel)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var selfDialogId = DialogId.Create(userId, peer);
        var dialogReadModel = await queryProcessor.ProcessAsync(new GetDialogByIdQuery(selfDialogId.Value));
        if (dialogReadModel == null)
        {
            if (obj.MaxId > 0)
            {
                await EnsureMessageExistsAsync(userId, obj.MaxId);
            }

            return await NotAffectedAsync(userId);
        }

        // max_id == 0 reads the whole dialog history.
        var maxId = obj.MaxId == 0 ? dialogReadModel.TopMessage : obj.MaxId;
        if (maxId <= dialogReadModel.ReadInboxMaxId)
        {
            return await NotAffectedAsync(userId);
        }

        var messageReadModel = await queryProcessor.ProcessAsync(new GetMessageByIdQuery(MessageId.Create(userId, maxId).Value));
        if (messageReadModel == null)
        {
            if (obj.MaxId == 0)
            {
                return await NotAffectedAsync(userId);
            }

            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        // max_id may point at an outgoing message; still find and mark the latest incoming message up to maxId.
        var incomingMessageReadModel = messageReadModel!.Out
            ? await queryProcessor.ProcessAsync(new GetLatestIncomingMessageQuery(
                userId,
                peer.PeerId,
                dialogReadModel.ReadInboxMaxId,
                maxId))
            : messageReadModel;
        if (incomingMessageReadModel == null)
        {
            return await NotAffectedAsync(userId);
        }

        var unreadCount = await queryProcessor.ProcessAsync(new GetUnreadCountQuery(userId, peer.PeerId, maxId));
        var command = new UpdateReadInboxMaxIdCommand(
            selfDialogId,
            input.ToRequestInfo(),
            maxId,
            incomingMessageReadModel.SenderUserId,
            incomingMessageReadModel.SenderMessageId,
            unreadCount);
        await commandBus.PublishAsync(command);
        return null!;
    }

    private async Task EnsureMessageExistsAsync(long userId, int messageId)
    {
        var messageReadModel = await queryProcessor.ProcessAsync(new GetMessageByIdQuery(MessageId.Create(userId, messageId).Value));
        if (messageReadModel == null)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }
    }

    private async Task<TAffectedMessages> NotAffectedAsync(long userId) => new()
    {
        Pts = (await ptsHelper.GetPtsForUserAsync(userId))?.Pts ?? ptsHelper.GetCachedPts(userId),
        PtsCount = 0
    };
}
