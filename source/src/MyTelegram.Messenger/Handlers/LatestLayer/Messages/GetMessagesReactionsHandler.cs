using MyTelegram.Messenger.Helpers;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Get message reactions.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getMessagesReactions"/> </c></para>
/// </summary>
internal sealed class GetMessagesReactionsHandler(
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IChatConverterService chatConverterService,
    IUserConverterService userConverterService,
    IChannelAppService channelAppService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetMessagesReactions, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestGetMessagesReactions obj)
    {
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        var isBroadcast = false;
        var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;

        if (peer.PeerType == PeerType.Channel)
        {
            var membershipChannel = await channelAppService.GetAsync((long?)peer.PeerId);
            if (membershipChannel == null)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }

            isBroadcast = membershipChannel!.Broadcast;

            // Reaction state of a channel's messages is member-only data; GetPeer validates no access
            // hash, so resolve membership explicitly.
            if (await channelAppService.SendRpcErrorIfNotChannelMemberAsync(input, membershipChannel!))
            {
                return null!;
            }
        }

        var readState = await queryProcessor.ProcessAsync(
            new GetUserConfigByKeyQuery(input.UserId, ReactionReadState.GetKey(peer)));
        var readDate = ReactionReadState.ParseReadDate(readState?.Value);
        var updates = new List<IUpdate>();
        var peers = new HashSet<Peer>();

        var messageIds = obj.Id.Distinct().ToList();
        var ids = messageIds.Select(id => MessageId.Create(ownerPeerId, id).Value).ToList();
        var messages = (await queryProcessor.ProcessAsync(new GetMessagesByIdListQuery(ids)))
            .ToDictionary(m => m.MessageId);
        foreach (var msgId in messageIds)
        {
            if (!messages.TryGetValue(msgId, out var msg) ||
                (peer.PeerType is PeerType.User or PeerType.Self && msg.ToPeerId != peer.PeerId))
            {
                continue;
            }

            var recentReactions2 = msg.RecentReactions2 ?? [];

            var nonPaidReactions = recentReactions2.Where(r => r.Reaction is not TReactionPaid).ToList();
            var chosenOrders = nonPaidReactions.Where(r => r.SenderUserId == input.UserId)
                .Select((r, i) => (Id: r.Reaction.GetReactionKey(), Order: i))
                .GroupBy(x => x.Id)
                .ToDictionary(g => g.Key, g => g.First().Order);
            var reactionCounts = (msg.Reactions ?? []).Select(r => (IReactionCount)new TReactionCount
            {
                Reaction = r.GetReaction(),
                Count = r.Count,
                ChosenOrder = chosenOrders.TryGetValue(r.GetReaction().GetReactionKey(), out var order) ? order : null
            }).ToList();

            // Paid reactions are surfaced through top_reactors only: listing them here would expose
            // the sender of a reaction they may have sent anonymously.
            var recentReactions = isBroadcast ? [] : nonPaidReactions.Select(r => (IMessagePeerReaction)new TMessagePeerReaction
            {
                PeerId = r.PeerId.ToPeer(),
                Date = r.Date,
                Big = r.Big,
                My = r.SenderUserId == input.UserId,
                Unread = msg.SenderUserId == input.UserId && ReactionReadState.IsUnread(r, input.UserId, readDate),
                Reaction = r.Reaction
            }).ToList();

            if (!isBroadcast)
                peers.UnionWith(nonPaidReactions.Select(r => r.PeerId));

            var isSavedMessages = SavedMessagesHelper.IsSavedMessagesPeer(peer, input.UserId);
            updates.Add(new TUpdateMessageReactions
            {
                Peer = isSavedMessages ? new TPeerUser { UserId = input.UserId } : peer.ToPeer(),
                MsgId = msgId,
                Reactions = new TMessageReactions
                {
                    Results = new TVector<IReactionCount>(reactionCounts),
                    RecentReactions = recentReactions.Count > 0 ? new TVector<IMessagePeerReaction>(recentReactions) : null,
                    TopReactors = TopReactorsConverter.ToTl(msg.TopReactors, input.UserId),
                    // Reactions on your own Saved Messages double as tags.
                    ReactionsAsTags = isSavedMessages,
                    CanSeeList = !isBroadcast
                }
            });
        }

        var chats = await chatConverterService.GetChannelListAsync(input,
            peers.Where(p => p.PeerType == PeerType.Channel).Select(p => p.PeerId).ToList());
        var allUserIds = peers.Where(p => p.PeerType == PeerType.User).Select(p => p.PeerId).ToList();
        var users = allUserIds.Count > 0
            ? await userConverterService.GetUserListAsync(input, allUserIds, false, false)
            : [];

        return new TUpdates
        {
            Updates = new TVector<IUpdate>(updates),
            Users = new TVector<IUser>(users),
            Chats = new TVector<IChat>(chats),
            Date = CurrentDate,
            Seq = 0
        };
    }
}
