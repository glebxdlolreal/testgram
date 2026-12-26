using MyTelegram.Messenger.Helpers;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Discussion;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Mark a <a href="https://corefork.telegram.org/api/threads">thread</a> as read
/// Possible errors
/// Code Type Description
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.readDiscussion"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ReadDiscussionHandler(
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IMongoDatabase mongoDatabase,
    IChannelAppService channelAppService,
    IThreadReadStateService threadReadStateService,
    IObjectMessageSender objectMessageSender) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestReadDiscussion, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestReadDiscussion obj)
    {
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        var generalTopic = false;
        if (peer.PeerType == PeerType.Channel)
        {
            var channel = await channelAppService.GetAsync((long?)peer.PeerId);
            if (channel == null) RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            if (await channelAppService.SendRpcErrorIfNoReadAccessAsync(input, channel!))
                return null!;

            generalTopic = channel!.Forum && obj.MsgId == ForumTopicHelper.GeneralTopicId;
        }

        var messageReadModel = await queryProcessor.ProcessAsync(new GetMessageByIdQuery(MessageId.Create(peer.PeerId, obj.MsgId).Value));
        if (messageReadModel == null && !generalTopic &&
            (peer.PeerType != PeerType.Channel || await ForumTopicHelper.GetTopicAsync(mongoDatabase, peer.PeerId, obj.MsgId) == null))
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        // The read pointer belongs to the thread, not to the discussion group: reading the comments
        // of one post must leave the rest of the group unread.
        // See https://corefork.telegram.org/api/threads
        if (!await threadReadStateService.SetInboxAsync(input.UserId, peer.PeerId, obj.MsgId, obj.ReadMaxId))
        {
            return new TBoolFalse();
        }

        await PushReadInboxAsync(input,
            peer.PeerId,
            obj.MsgId,
            obj.ReadMaxId,
            // Present when the thread is the comment section of a channel post, so that clients can
            // clear the unread comment badge shown on the post itself.
            messageReadModel?.PostChannelId,
            messageReadModel?.PostMessageId);

        // Everyone whose comments were just read learns about it through
        // updateReadChannelDiscussionOutbox, which drives the read marks on their own messages.
        var readAuthorUserIds = await threadReadStateService.MarkOutboxReadAsync(peer.PeerId, obj.MsgId,
            obj.ReadMaxId, input.UserId, generalTopic);
        foreach (var authorUserId in readAuthorUserIds)
        {
            var outboxUpdates = new TUpdates
            {
                Updates = new TVector<IUpdate>(new TUpdateReadChannelDiscussionOutbox
                {
                    ChannelId = peer.PeerId,
                    TopMsgId = obj.MsgId,
                    ReadMaxId = obj.ReadMaxId
                }),
                Users = new TVector<IUser>(),
                Chats = new TVector<IChat>(),
                Date = DateTime.UtcNow.ToTimestamp()
            };

            await objectMessageSender.PushMessageToPeerAsync(authorUserId.ToUserPeer(), outboxUpdates);
        }

        return new TBoolTrue();
    }

    /// <summary>
    /// Tells the other sessions of the reader how far this thread has been read.
    /// </summary>
    private Task PushReadInboxAsync(IRequestInput input,
        long channelId,
        int topMsgId,
        int readMaxId,
        long? broadcastId,
        int? broadcastPost)
    {
        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateReadChannelDiscussionInbox
            {
                ChannelId = channelId,
                TopMsgId = topMsgId,
                ReadMaxId = readMaxId,
                BroadcastId = broadcastId,
                BroadcastPost = broadcastPost
            }),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp()
        };

        return objectMessageSender.PushMessageToPeerAsync(
            input.UserId.ToUserPeer(),
            updates,
            excludeAuthKeyId: input.PermAuthKeyId);
    }
}
