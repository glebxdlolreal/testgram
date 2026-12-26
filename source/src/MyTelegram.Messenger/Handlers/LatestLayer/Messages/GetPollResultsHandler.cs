using MyTelegram.Converters;
using MyTelegram.Domain.Aggregates.Dialog;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Get poll results
/// Possible errors
/// Code Type Description
/// 400 MESSAGE_ID_INVALID The provided message id is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getPollResults"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetPollResultsHandler(IQueryProcessor queryProcessor, IPeerHelper peerHelper, IAccessHashHelper2 hashes,
    IPollConverterService pollConverterService, IChannelAppService channelAppService, IMessageAppService messageAppService) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetPollResults, MyTelegram.Schema.IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestGetPollResults obj)
    {
        await hashes.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer.PeerType == PeerType.Channel)
        {
            var channelReadModel = await channelAppService.GetAsync((long?)peer.PeerId);
            if (channelReadModel == null)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }

            // Poll results — and recent voter identities for public_voters polls — are member-only
            // data. GetPeer validates no access hash, so resolving the peer proves nothing.
            if (await channelAppService.SendRpcErrorIfNotChannelMemberAsync(input, channelReadModel!))
            {
                return null!;
            }
        }

        var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;
        var message = await queryProcessor.ProcessAsync(new GetMessageByPeerIdAndMessageIdQuery(ownerPeerId, obj.MsgId));
        var pollId = message?.PollId;
        if (pollId == null || message!.ToPeerId != peer.PeerId)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var pollReadModel = await queryProcessor.ProcessAsync(new GetPollQuery(pollId!.Value));
        if (pollReadModel == null)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        // The client already holds this exact state, so there is nothing to send back.
        if (obj.PollHash != 0 && obj.PollHash == PollHashHelper.ComputeHash(pollReadModel!))
        {
            return new TUpdates
            {
                Updates = [],
                Users = [],
                Chats = [],
                Date = CurrentDate,
                Seq = 0
            };
        }

        var voterId = (await messageAppService.GetDefaultSendAsAsync(input.UserId, peer))?.PeerId ?? input.UserId;
        var pollAnswers = await queryProcessor.ProcessAsync(new GetPollAnswerVotersQuery(pollId.Value, voterId));

        IReadOnlyCollection<long>? recentVoterPeerIds = null;
        if (pollReadModel!.PublicVoters)
        {
            recentVoterPeerIds = await queryProcessor.ProcessAsync(
                new GetRecentPollVotersQuery(pollReadModel.PollId, MyTelegramConsts.MaxPollRecentVoters));
        }

        // min: false — this answer goes to the requesting user, so the chosen flags matter.
        // A min result makes clients discard them.
        var updates = pollConverterService.ToPollUpdates(pollReadModel,
            pollAnswers?.Select(p => p.Option).ToArray() ?? [],
            min: false,
            peer: peer,
            msgId: obj.MsgId,
            recentVoterPeerIds: recentVoterPeerIds,
            selfUserId: input.UserId,
            includePoll: true);
        if (updates is TUpdateShort { Update: TUpdateMessagePoll update })
        {
            update.TopMsgId = message!.TopMsgId;
            if (pollReadModel.PublicVoters && pollReadModel.CreatorUserId == input.UserId &&
                update.Results is TPollResults results)
            {
                var dialog = await queryProcessor.ProcessAsync(new GetDialogByIdQuery(DialogId.Create(input.UserId, peer).Value));
                results.HasUnreadVotes = dialog?.UnreadPolls?.Any(v => v.MessageId == obj.MsgId) == true;
            }
        }
        return updates;
    }
}
