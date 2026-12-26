using System.Text;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Get poll results for non-anonymous polls
/// Possible errors
/// Code Type Description
/// 403 BROADCAST_FORBIDDEN Channel poll voters and reactions cannot be fetched to prevent deanonymization.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 403 POLL_VOTE_REQUIRED Cast a vote in the poll before calling this method.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getPollVotes"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetPollVotesHandler(IQueryProcessor queryProcessor, IChatConverterService chatConverterService,
    IUserConverterService userConverterService, IChannelAppService channelAppService, IPeerHelper peerHelper,
    IAccessHashHelper2 hashes, IMessageAppService messageAppService) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetPollVotes, MyTelegram.Schema.Messages.IVotesList>
{
    protected override async Task<MyTelegram.Schema.Messages.IVotesList> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestGetPollVotes obj)
    {
        await hashes.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;
        if (peer.PeerType == PeerType.Channel)
        {
            var channelReadModel = await channelAppService.GetAsync((long?)peer.PeerId);
            if (channelReadModel == null)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }

            if (channelReadModel!.Broadcast)
            {
                RpcErrors.RpcErrors403.BroadcastForbidden.ThrowRpcError();
            }

            // Voter identities are member-only data. A non-member must not be able to enumerate who
            // voted in a supergroup poll; obj.Peer.ToPeer() validates no access hash, so resolving the
            // peer proves nothing about membership.
            if (await channelAppService.SendRpcErrorIfNotChannelMemberAsync(input, channelReadModel))
            {
                return null!;
            }
        }

        var messageReadModel = await queryProcessor.ProcessAsync(new GetMessageByPeerIdAndMessageIdQuery(ownerPeerId, obj.Id));
        if (messageReadModel == null || messageReadModel.PollId == null || messageReadModel.ToPeerId != peer.PeerId)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var pollId = messageReadModel!.PollId!.Value;
        var pollReadModel = await queryProcessor.ProcessAsync(new GetPollQuery(pollId));
        if (pollReadModel == null)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        // Anonymous polls (public_voters = false) must never expose voter identities. Attributed vote
        // documents are stored for every poll regardless of anonymity, so without this gate any
        // participant — or the creator, who skips the participation check — could deanonymize every
        // voter. Return an empty list, matching GetPollResultsHandler, which omits recent voters unless
        // PublicVoters is set.
        if (!pollReadModel!.PublicVoters || (pollReadModel.HideResultsUntilClose &&
            !pollReadModel.Closed && pollReadModel.CreatorUserId != input.UserId &&
            (pollReadModel.CloseDate is null or 0 || pollReadModel.CloseDate > CurrentDate)))
        {
            return new TVotesList
            {
                Count = 0,
                Chats = new TVector<IChat>(),
                Users = new TVector<IUser>(),
                Votes = []
            };
        }

        // You have to participate before you get to see who voted for what. The poll's own
        // creator is exempt, since they need the breakdown regardless.
        if (pollReadModel!.CreatorUserId != input.UserId)
        {
            var voterId = (await messageAppService.GetDefaultSendAsAsync(input.UserId, peer))?.PeerId ?? input.UserId;
            var ownVotes = await queryProcessor.ProcessAsync(new GetPollAnswerVotersQuery(pollId, voterId));
            if (ownVotes.Count == 0)
            {
                RpcErrors.RpcErrors403.PollVoteRequired.ThrowRpcError();
            }
        }

        var limit = obj.Limit;
        if (limit <= 0 || limit > 500)
        {
            limit = 100;
        }

        int.TryParse(obj.Offset, out var offset);
        offset = Math.Max(offset, 0);
        var votesPage = await queryProcessor.ProcessAsync(new GetPollVotesQuery(pollId, obj.Option, offset, limit + 1));
        var voters = votesPage.GroupBy(p => p.VoterPeerId).ToList();
        var nextOffset = voters.Count > limit ? ((long)offset + limit).ToString() : null;
        var totalCount = await queryProcessor.ProcessAsync(new GetPollVotesCountQuery(pollId, obj.Option));

        var result = new TVotesList
        {
            // Total across the whole poll, not just this page — clients render it as
            // "N votes" next to the option.
            Count = (int)totalCount,
            NextOffset = nextOffset,
            Chats = new TVector<IChat>(),
            Users = new TVector<IUser>(),
            Votes = []
        };

        // One entry per voter: several options collapse into messagePeerVoteMultiple.
        var userIds = new List<long>();
        var channelIds = new HashSet<long>();
        foreach (var group in voters.Take(limit))
        {
            var votes = group.ToList();
            var date = votes.Max(p => p.Date);
            if (date == 0)
            {
                date = messageReadModel.Date;
            }

            var voterPeer = peerHelper.GetPeer(group.Key).ToPeer()!;
            if (voterPeer is TPeerChannel channel)
            {
                channelIds.Add(channel.ChannelId);
            }
            else
            {
                userIds.Add(group.Key);
            }

            result.Votes.Add(votes.Count == 1
                ? new TMessagePeerVote
                {
                    Date = date,
                    Option = votes[0].Option,
                    Peer = voterPeer
                }
                : new TMessagePeerVoteMultiple
                {
                    Date = date,
                    Options = new TVector<ReadOnlyMemory<byte>>(
                        votes.Select(p => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(p.Option))),
                    Peer = voterPeer
                });
        }

        if (peer.PeerType == PeerType.Channel)
        {
            channelIds.Add(peer.PeerId);
        }

        if (channelIds.Count > 0)
        {
            var ids = channelIds.ToList();
            var members = await queryProcessor.ProcessAsync(new GetChannelMemberListByChannelIdListQuery(input.UserId, ids));
            result.Chats.AddRange(await chatConverterService.GetChannelListAsync(input, ids, members));
        }

        if (userIds.Count > 0)
        {
            result.Users.AddRange(await userConverterService.GetUserListAsync(input, userIds, false, false));
        }

        return result;
    }
}
