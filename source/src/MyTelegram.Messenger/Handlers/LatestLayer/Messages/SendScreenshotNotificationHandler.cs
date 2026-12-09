namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Notify the other user in a private chat that a screenshot of the chat was taken.
/// Possible errors
/// Code Type Description
/// 400 INPUT_USER_DEACTIVATED The specified user was deleted.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 REPLY_MESSAGE_ID_INVALID The specified reply-to message ID is invalid.
/// 400 STORY_ID_INVALID The specified story ID is invalid.
/// 403 USER_IS_BLOCKED You were blocked by this user.
/// 400 YOU_BLOCKED_USER You blocked this user.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.sendScreenshotNotification"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SendScreenshotNotificationHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IUserAppService userAppService,
    IBlockCacheAppService blockCacheAppService,
    IQueryProcessor queryProcessor,
    IMessageAppService messageAppService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSendScreenshotNotification, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestSendScreenshotNotification obj)
    {
        if (obj.Peer is null or TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await accessHashHelper2.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerType != PeerType.User || peer.PeerId <= 0 || peer.PeerId == input.UserId)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var targetUser = await userAppService.GetAsync((long?)peer!.PeerId);
        if (targetUser == null)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (targetUser!.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.InputUserDeactivated.ThrowRpcError();
        }

        if (await blockCacheAppService.IsBlockedAsync(input.UserId, peer.PeerId))
        {
            RpcErrors.RpcErrors400.YouBlockedUser.ThrowRpcError();
        }

        if (await blockCacheAppService.IsBlockedAsync(peer.PeerId, input.UserId))
        {
            RpcErrors.RpcErrors403.UserIsBlocked.ThrowRpcError();
        }

        IInputReplyTo? effectiveReplyTo = null;
        switch (obj.ReplyTo)
        {
            case TInputReplyToMessage replyToMessage:
                if (replyToMessage.ReplyToMsgId < 0)
                {
                    RpcErrors.RpcErrors400.ReplyMessageIdInvalid.ThrowRpcError();
                }

                if (replyToMessage.ReplyToMsgId > 0)
                {
                    var replyMessage = await queryProcessor.ProcessAsync(
                        new GetMessageByIdQuery(MessageId.Create(input.UserId, replyToMessage.ReplyToMsgId).Value));
                    if (replyMessage == null ||
                        (replyMessage.ToPeerId != peer.PeerId && replyMessage.SenderUserId != peer.PeerId))
                    {
                        RpcErrors.RpcErrors400.ReplyMessageIdInvalid.ThrowRpcError();
                    }

                    effectiveReplyTo = replyToMessage;
                }
                break;

            case TInputReplyToStory replyToStory:
                if (replyToStory.StoryId <= 0)
                {
                    RpcErrors.RpcErrors400.StoryIdInvalid.ThrowRpcError();
                }

                effectiveReplyTo = replyToStory;
                break;
        }

        var randomId = obj.RandomId != 0 ? obj.RandomId : Random.Shared.NextInt64();
        var sendInput = new SendMessageInput(
            input.ToRequestInfo() with { ReqMsgId = 0, RequestId = Guid.NewGuid() },
            input.UserId,
            peer,
            string.Empty,
            randomId,
            inputReplyTo: effectiveReplyTo,
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: new TMessageActionScreenshotTaken());

        await messageAppService.SendMessageAsync([sendInput]);

        return new TUpdates
        {
            Updates = new TVector<IUpdate>(),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = CurrentDate,
            Seq = 0
        };
    }
}
