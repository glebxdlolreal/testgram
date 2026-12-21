using MyTelegram.Domain.Aggregates.Poll;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.ActionBar;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Vote in a <a href="https://corefork.telegram.org/constructor/poll">poll</a>Starting from layer 159, the vote will be sent from the peer specified using <a href="https://corefork.telegram.org/method/messages.saveDefaultSendAs">messages.saveDefaultSendAs</a>.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 MESSAGE_ID_INVALID The provided message id is invalid.
/// 400 MESSAGE_POLL_CLOSED Poll closed.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 OPTIONS_TOO_MUCH Too many options provided.
/// 400 OPTION_INVALID Invalid option selected.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 REVOTE_NOT_ALLOWED You cannot change your vote.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.sendVote"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SendVoteHandler(
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IAccessHashHelper2 hashes,
    IMessageAppService messageAppService,
    IChannelAppService channelAppService) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSendVote, MyTelegram.Schema.IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestSendVote obj)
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

            // Voting is a write into the channel's poll; a non-member must not be able to cast or
            // stuff votes. GetPeer validates no access hash, so resolve membership explicitly.
            if (await channelAppService.SendRpcErrorIfNotChannelMemberAsync(input, channelReadModel!))
            {
                return null!;
            }
        }

        var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;
        var pollId = await queryProcessor.ProcessAsync(new GetPollIdByMessageIdQuery(peer.PeerId, obj.MsgId, ownerPeerId), default);
        if (pollId == null)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var pollReadModel = await queryProcessor.ProcessAsync(new GetPollQuery(pollId!.Value));
        if (pollReadModel == null)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        if (pollReadModel!.Closed || (pollReadModel.CloseDate is > 0 && pollReadModel.CloseDate <= CurrentDate))
        {
            RpcErrors.RpcErrors400.MessagePollClosed.ThrowRpcError();
        }

        if (obj.Options.Count > 0)
        {
            if (pollReadModel.CountriesIso2 is { Length: > 0 } codes)
            {
                var user = await queryProcessor.ProcessAsync(new GetUserByIdQuery(input.UserId));
                var country = PhoneCountryResolver.ResolveIso2(user?.PhoneNumber);
                if (country is null or "FT" || !codes.Contains(country))
                    RpcErrors.RpcErrors403.ChatWriteForbidden.ThrowRpcError();
            }
            if (pollReadModel.SubscribersOnly)
            {
                // A forwarded copy has its own date and destination, neither determines eligibility.
                var origin = pollReadModel.ToPeerId;
                var originalId = await queryProcessor.ProcessAsync(new GetMessageIdByPollIdQuery(origin, pollReadModel.PollId));
                var original = originalId.HasValue
                    ? await queryProcessor.ProcessAsync(new GetMessageByPeerIdAndMessageIdQuery(origin, originalId.Value)) : null;
                var member = await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(origin, input.UserId));
                if (original == null || original.PollId != pollReadModel.PollId ||
                    !EligibleSubscriber(member, original.Date, CurrentDate))
                    RpcErrors.RpcErrors403.ChatWriteForbidden.ThrowRpcError();
            }
        }
        var voterPeerId = (await messageAppService.GetDefaultSendAsAsync(input.UserId, peer, rejectInvalid: true))?.PeerId ?? input.UserId;

        var command = new VoteCommand(PollId.With(pollReadModel.Id), input.ToRequestInfo(), voterPeerId, obj.Options.Select(p => p).ToList());
        await commandBus.PublishAsync(command, default);
        return null!;
    }

    internal static bool EligibleSubscriber(IChannelMemberReadModel? member, int posted, int now) =>
        member is { Left: false, Kicked: false, Date: > 0 } && (long)posted - member.Date >= 86400 &&
        !BannedRightsHelper.IsCurrentlyKicked(member, now) &&
        (member.SubscriptionUntilDate is null or 0 || member.SubscriptionUntilDate > now);
}
