using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Discussion;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Get <a href="https://corefork.telegram.org/api/threads">discussion message</a> from the <a href="https://corefork.telegram.org/api/discussion">associated discussion group</a> of a channel to show it on top of the comment section, without actually joining the group
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 TOPIC_ID_INVALID The specified topic ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getDiscussionMessage"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetDiscussionMessageHandler(IPeerHelper peerHelper, IQueryProcessor queryProcessor, IChannelAppService channelAppService, //ILayeredService<IChannelConverter> layeredChatService,
 IChatConverterService chatConverterService, IMessageConverterService messageConverterService, IUserConverterService userConverterService, IThreadReadStateService threadReadStateService, IPhotoAppService photoAppService, IMinConstructorReducer minConstructorReducer) : RpcResultObjectHandler<RequestGetDiscussionMessage, IDiscussionMessage>
{
    protected override async Task<IDiscussionMessage> HandleCoreAsync(IRequestInput input, RequestGetDiscussionMessage obj)
    {
        // peer is the channel peer
        var peer = peerHelper.GetPeer(obj.Peer);
        var channelReadModel = await channelAppService.GetAsync(peer.PeerId);
        if (channelReadModel == null!)
        {
            RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
        }

        // A discussion preview is public for a public channel/linked discussion group, but a private
        // channel's thread must not be readable by a non-member. GetPeer validates no access hash and
        // channel ids are sequential, so gate membership; the helper permits public/broadcast/linked
        // channels and only errors on a private group. See messages.getHistory.
        if (await channelAppService.SendRpcErrorIfNotChannelMemberAsync(input, channelReadModel!))
        {
            return null!;
        }

        var query = new GetDiscussionMessageQuery(channelReadModel!.Broadcast, peer.PeerId, obj.MsgId);
        var messageReadModel = await queryProcessor.ProcessAsync(query);
        if (messageReadModel == null)
        {
            return new TDiscussionMessage
            {
                Chats = new TVector<IChat>(),
                Messages = new TVector<IMessage>(),
                Users = new TVector<IUser>(),
            };
        }

        // An album post is auto-forwarded to the discussion group as several grouped messages, and the
        // whole group has to be returned in reverse chronological order: the last message of the
        // response is the one that started the comment section, and it is the thread root.
        // See https://corefork.telegram.org/api/discussion
        var threadMessages = await GetThreadStarterMessagesAsync(messageReadModel);

        // The thread lives in the discussion group and carries its own read state; the group dialog's
        // read state describes the whole group and says nothing about this comment section.
        // See https://corefork.telegram.org/api/threads
        var threadChannelId = messageReadModel.ToPeerId;
        var topMsgId = threadMessages[^1].MessageId;
        var readState = await threadReadStateService.GetAsync(input.UserId, threadChannelId, topMsgId);
        var readInboxMaxId = readState?.ReadInboxMaxId ?? 0;
        var generalTopic = channelReadModel.Forum && threadChannelId == peer.PeerId && topMsgId == ForumTopicHelper.GeneralTopicId;
        var unreadCount = await threadReadStateService.GetUnreadCountAsync(threadChannelId, topMsgId, readInboxMaxId,
            input.UserId, generalTopic);

        List<long> channelIds = [peer.PeerId, threadChannelId];
        var channelReadModels = await channelAppService.GetListAsync(channelIds);

        var messages = messageConverterService.ToMessageList(
            input.UserId,
            threadMessages,
            null,
            null,
            null);
        var photoReadModels = await photoAppService.GetPhotosAsync(channelReadModels);
        var channelMemberReadModels = await queryProcessor.ProcessAsync(new GetChannelMemberListByChannelIdListQuery(input.UserId, channelIds));
        var chats = await chatConverterService.ToChannelListResponseAsync(input, channelReadModels, photoReadModels, channelMemberReadModels);

        // messages.discussionMessage carries the users referenced by the returned messages; without
        // them the client cannot render the sender of the thread starter.
        var userIds = threadMessages
            .Where(p => p.SenderUserId > 0)
            .Select(p => p.SenderUserId)
            .Distinct()
            .ToList();

        var users = userIds.Count == 0
            ? []
            : await userConverterService.GetUserListAsync(input, userIds);

        // The thread starter's sender is somebody the caller may have no relationship with — they are
        // reading a comment section without joining the group — so it goes out as min and gets
        // addressed through an input*FromMessage citation. See https://corefork.telegram.org/api/min
        minConstructorReducer.Reduce(input, threadMessages, users, chats);

        return new TDiscussionMessage
        {
            Chats = [.. chats],
            Messages = [.. messages],
            Users = [.. users],
            MaxId = threadMessages[^1].Reply?.MaxId,
            ReadInboxMaxId = readState?.ReadInboxMaxId,
            ReadOutboxMaxId = readState?.ReadOutboxMaxId,
            UnreadCount = unreadCount
        };
    }

    /// <summary>
    /// The messages that start the thread, in reverse chronological order. A single post produces one
    /// message; an album is auto-forwarded to the discussion group as a whole group of messages, and
    /// then the oldest one - the last of the response - is the thread root replies are attached to.
    /// See https://corefork.telegram.org/api/discussion
    /// </summary>
    private async Task<IReadOnlyList<IMessageReadModel>> GetThreadStarterMessagesAsync(IMessageReadModel messageReadModel)
    {
        if (messageReadModel.GroupedId is not > 0)
        {
            return [messageReadModel];
        }

        var albumMessages = await queryProcessor.ProcessAsync(
            new GetMessagesByGroupedIdQuery(messageReadModel.OwnerPeerId, messageReadModel.GroupedId.Value));

        if (albumMessages.Count == 0)
        {
            return [messageReadModel];
        }

        return [.. albumMessages.OrderByDescending(p => p.MessageId)];
    }
}
