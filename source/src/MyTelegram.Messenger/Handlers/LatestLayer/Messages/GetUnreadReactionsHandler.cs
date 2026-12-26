namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Get unread reactions to messages you sent.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getUnreadReactions"/> </c></para>
/// </summary>
internal sealed class GetUnreadReactionsHandler(
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IMessageAppService messageAppService,
    IMessageConverterService messageConverterService,
    IChatConverterService chatConverterService,
    IUserConverterService userConverterService,
    IChannelAppService channelAppService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetUnreadReactions, MyTelegram.Schema.Messages.IMessages>
{
    protected override async Task<MyTelegram.Schema.Messages.IMessages> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestGetUnreadReactions obj)
    {
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        var savedPeer = obj.SavedPeerId == null ? null : peerHelper.GetPeer(obj.SavedPeerId, input.UserId);
        var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;

        // Reactions to broadcast posts are anonymous and never unread for anyone (the post is the
        // channel's, not its author's), so there is nothing to walk. The empty answer is also what
        // lets a client holding a stale counter call messages.readReactions and drop the badge.
        if (peer.PeerType == PeerType.Channel)
        {
            var channel = await channelAppService.GetAsync((long?)peer.PeerId);
            if (channel == null)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }

            if (await channelAppService.SendRpcErrorIfNotChannelMemberAsync(input, channel!))
            {
                return null!;
            }

            if (channel!.Broadcast)
            {
                return new TMessages
                {
                    Messages = new TVector<IMessage>(),
                    Chats = new TVector<IChat>(),
                    Users = new TVector<IUser>(),
                    Topics = new TVector<IForumTopic>()
                };
            }
        }

        var allTopics = obj.TopMsgId == null && savedPeer == null;
        var dates = await queryProcessor.ProcessAsync(GetReactionReadDatesQuery.ForPeer(
            input.UserId, peer, obj.TopMsgId, savedPeer, includeTopics: allTopics));
        var readDate = dates.GetDate(peer, obj.TopMsgId, savedPeer);
        var limit = obj.Limit > 0 ? Math.Min(obj.Limit, 100) : 20;
        var query = new GetMessagesWithUnreadReactionsQuery(ownerPeerId, input.UserId, peer,
            obj.OffsetId, obj.AddOffset, limit, obj.MaxId, obj.MinId, readDate, obj.TopMsgId, savedPeer);
        var messageReadModels = allTopics && dates.HasTopicReadsAfter(readDate)
            ? await GetUnreadAcrossTopicsAsync(query, dates)
            : await queryProcessor.ProcessAsync(query);

        // Build the real messages: returning stubs would leave the client with blank rows.
        var messages = messageConverterService.ToMessageList(input.UserId, messageReadModels, [], [], []);

        var (userIds, channelIds) = messageAppService.GetExtraPeerIds(messageReadModels);
        var channelIdList = channelIds.ToList();
        var channelMemberReadModels = await queryProcessor.ProcessAsync(
            new GetChannelMemberListByChannelIdListQuery(input.UserId, channelIdList));
        var channels = await chatConverterService.GetChannelListAsync(input, channelIdList, channelMemberReadModels);
        var users = await userConverterService.GetUserListAsync(input, userIds.ToList(), false, false);

        return new TMessages
        {
            Messages = [.. messages],
            Chats = [.. channels],
            Users = [.. users],
            Topics = new TVector<IForumTopic>()
        };
    }

    private async Task<IReadOnlyCollection<IMessageReadModel>> GetUnreadAcrossTopicsAsync(
        GetMessagesWithUnreadReactionsQuery query, ReactionReadDates dates)
    {
        var result = new List<IMessageReadModel>(query.Limit);
        var skip = Math.Max(0, query.AddOffset);
        var page = query with { AddOffset = 0, Limit = 100 };
        while (result.Count < query.Limit)
        {
            var candidates = await queryProcessor.ProcessAsync(page);
            foreach (var message in candidates)
            {
                var readDate = dates.GetDate(message);
                if (message.RecentReactions2?.Any(r => ReactionReadState.IsUnread(r, query.SenderUserId, readDate)) != true)
                {
                    continue;
                }

                if (skip > 0)
                {
                    skip--;
                    continue;
                }

                result.Add(message);
                if (result.Count == query.Limit)
                {
                    break;
                }
            }

            if (candidates.Count < page.Limit)
            {
                break;
            }

            page = page with { OffsetId = candidates.Last().MessageId };
        }

        return result;
    }
}
