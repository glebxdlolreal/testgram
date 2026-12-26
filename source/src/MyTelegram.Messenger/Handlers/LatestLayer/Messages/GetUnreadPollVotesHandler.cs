using MyTelegram.Domain.Aggregates.Dialog;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Get your own polls that have received votes you haven't read yet. Only meaningful for
/// non-anonymous (<c>public_voters</c>) polls, since anonymous votes are never attributed.
/// Possible errors
/// Code Type Description
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getUnreadPollVotes"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetUnreadPollVotesHandler(
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IAccessHashHelper2 hashes,
    IChannelAppService channels,
    IMessageAppService messageAppService,
    IUserConverterService userConverter,
    IChatConverterService chatConverter,
    IMessageConverterService messageConverterService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetUnreadPollVotes, MyTelegram.Schema.Messages.IMessages>
{
    protected override async Task<MyTelegram.Schema.Messages.IMessages> HandleCoreAsync(IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetUnreadPollVotes obj)
    {
        await hashes.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer.PeerType == PeerType.Channel)
        {
            var channel = await channels.GetAsync((long?)peer.PeerId);
            if (channel == null) RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            if (await channels.SendRpcErrorIfNotChannelMemberAsync(input, channel!)) return null!;
        }
        var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;

        var dialog = await queryProcessor.ProcessAsync(new GetDialogByIdQuery(DialogId.Create(input.UserId, peer).Value));
        var ids = dialog?.UnreadPolls;
        var limit = obj.Limit > 0 ? Math.Min(obj.Limit, 100) : 20;
        var page = ids == null ? null : PollVoteReadState.Page(ids, obj.TopMsgId, obj.OffsetId,
            Math.Min(0, obj.AddOffset), obj.MaxId, obj.MinId, ids.Count);
        if (page is { Count: 0 }) return EmptyMessages();

        // Old projections only have a timestamp. Scan in bounded batches until the unread page is full.
        var readDate = 0;
        if (page == null)
        {
            foreach (var topic in new int?[] { null, obj.TopMsgId }.Distinct())
            {
                var state = await queryProcessor.ProcessAsync(new GetUserConfigByKeyQuery(input.UserId, PollVoteReadState.GetKey(peer, topic)));
                readDate = Math.Max(readDate, PollVoteReadState.ParseReadDate(state?.Value));
            }
        }
        var unreadMessages = new List<IMessageReadModel>();
        var polls = new Dictionary<long, IPollReadModel>();
        var offset = page == null ? obj.OffsetId : 0;
        var skip = Math.Max(0, obj.AddOffset);
        var position = 0;
        while (unreadMessages.Count < limit && (page == null || position < page.Count))
        {
            var batchIds = page?.Skip(position).Take(100).ToList();
            position += batchIds?.Count ?? 0;
            var batch = await queryProcessor.ProcessAsync(new GetPollMessagesQuery(ownerPeerId, input.UserId,
                offset, 0, 100, obj.MaxId, obj.MinId, obj.TopMsgId, peer.PeerId, batchIds));
            if (batch.Count == 0)
            {
                if (page == null) break;
                continue;
            }
            var candidates = await queryProcessor.ProcessAsync(new GetPollsQuery(batch.Select(m => m.PollId!.Value).Distinct().ToList()));
            var eligible = candidates.Where(p => p.PublicVoters && p.CreatorUserId == input.UserId).ToDictionary(p => p.PollId);
            if (page == null && eligible.Count != 0)
            {
                var voted = await queryProcessor.ProcessAsync(
                    new GetPollIdsWithUnreadVotesQuery([.. eligible.Keys], readDate, input.UserId));
                eligible = eligible.Where(p => voted.Contains(p.Key)).ToDictionary();
            }
            foreach (var message in batch)
            {
                if (!eligible.TryGetValue(message.PollId!.Value, out var poll)) continue;
                if (skip > 0) { skip--; continue; }
                unreadMessages.Add(message);
                polls[poll.PollId] = poll;
                if (unreadMessages.Count == limit) break;
            }
            if (page != null) continue;
            if (batch.Count < 100) break;
            offset = batch.Last().MessageId;
        }
        if (unreadMessages.Count == 0) return EmptyMessages();

        var chosenOptions = await queryProcessor.ProcessAsync(
            new GetChosenVoteAnswersQuery([.. polls.Keys], input.UserId));

        var messages = messageConverterService.ToMessageList(
            input.UserId,
            unreadMessages,
            polls.Values.ToList(),
            chosenOptions,
            null);

        foreach (var message in messages.OfType<TMessage>())
            if (message.Media is TMessageMediaPoll { Results: TPollResults results }) results.HasUnreadVotes = true;

        var (userIds, channelIds) = messageAppService.GetExtraPeerIds(unreadMessages);
        foreach (var poll in polls.Values)
        {
            userIds.UnionWith(poll.Answers.Where(a => a.AddedByPeerId.HasValue).Select(a => a.AddedByPeerId!.Value));
            foreach (var voterId in (poll.AnswerVoters ?? []).SelectMany(v => v.RecentVoterIds ?? []))
            {
                if (peerHelper.GetPeerType(voterId) == PeerType.Channel) channelIds.Add(voterId);
                else userIds.Add(voterId);
            }
        }
        var users = await userConverter.GetUserListAsync(input, [.. userIds], false, false);
        var memberships = await queryProcessor.ProcessAsync(new GetChannelMemberListByChannelIdListQuery(input.UserId, [.. channelIds]));
        var chats = await chatConverter.GetChannelListAsync(input, [.. channelIds], memberships);
        return new TMessages
        {
            Messages = new TVector<IMessage>(messages),
            Chats = [.. chats],
            Users = [.. users],
            Topics = new TVector<IForumTopic>()
        };
    }

    private static TMessages EmptyMessages()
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
