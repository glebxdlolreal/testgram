using EventFlow.Exceptions;
using MyTelegram.Schema.Extensions;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Interfaces;

namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

public class ReactionDomainEventHandler(
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IAckCacheService ackCacheService,
    IQueryProcessor queryProcessor,
    IPtsHelper ptsHelper,
    IChannelAppService channelAppService,
    IPeerHelper peerHelper,
    IChatConverterService chatConverterService,
    IBotUpdatesSender botUpdatesSender, MessagePushDataBuilder? pushBuilder = null)
    : DomainEventHandlerBase(objectMessageSender, commandBus, idGenerator, ackCacheService),
        ISubscribeSynchronousTo<MessageAggregate, MessageId, MessageReactionsUpdatedEvent>
{
    public async Task HandleAsync(
        IDomainEvent<MessageAggregate, MessageId, MessageReactionsUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var e = domainEvent.AggregateEvent;
        var messageItem = e.MessageItem;
        var reactions = e.Reactions;

        var isChannel = messageItem.OwnerPeer.PeerType == PeerType.Channel && messageItem.ToPeer.PeerType == PeerType.Channel;
        if (isChannel)
        {
            var channel = await channelAppService.GetAsync(messageItem.OwnerPeer.PeerId);
            isChannel = channel?.Broadcast ?? false;
        }

        // Reactions on your own Saved Messages double as tags.
        var reactionsAsTags = SavedMessagesHelper.IsSavedMessagesChatMessage(
            messageItem.OwnerPeer.PeerId,
            messageItem.ToPeer.PeerType,
            messageItem.ToPeer.PeerId,
            messageItem.QuickReplyItem != null);

        // chosen_order, my and unread are per-viewer, so the payload is rebuilt for each recipient
        // rather than sharing one object across the broadcast.
        TMessageReactions BuildMessageReactions(long viewerUserId)
        {
            var viewerReactionOrders = reactions
                .Where(r => r.UserId == viewerUserId && !r.IsPaid)
                .Select((r, i) => (Id: r.GetReactionId(), Order: i))
                .GroupBy(x => x.Id)
                .ToDictionary(g => g.Key, g => g.First().Order);

            var reactionCounts = reactions
                .GroupBy(r => r.GetReactionId())
                .Select(g =>
                {
                    var first = g.First();
                    return (IReactionCount)new TReactionCount
                    {
                        Reaction = first.IsPaid ? new TReactionPaid()
                            : string.IsNullOrEmpty(first.Emoticon)
                            ? new TReactionCustomEmoji { DocumentId = first.CustomEmojiDocumentId!.Value }
                            : (IReaction)new TReactionEmoji { Emoticon = first.Emoticon },
                        Count = g.Sum(r => r.Count),
                        ChosenOrder = viewerReactionOrders.TryGetValue(g.Key, out var order) ? order : (int?)null
                    };
                })
                .ToList();

            // Paid reactions are surfaced through top_reactors only: listing them here would expose
            // the sender of a reaction they may have chosen to send anonymously.
            var recentReactions = isChannel
                ? []
                : reactions.Where(r => !r.IsPaid).Select(r => (IMessagePeerReaction)new TMessagePeerReaction
                {
                    PeerId = r.GetVisiblePeer().ToPeer(),
                    Date = r.Date ?? 0,
                    Big = r.Big,
                    My = r.UserId == viewerUserId,
                    Unread = r.UserId != viewerUserId && messageItem.SenderUserId == viewerUserId,
                    Reaction = string.IsNullOrEmpty(r.Emoticon)
                        ? new TReactionCustomEmoji { DocumentId = r.CustomEmojiDocumentId!.Value }
                        : new TReactionEmoji { Emoticon = r.Emoticon }
                }).ToList();

            return new TMessageReactions
            {
                Min = viewerUserId == 0,
                Results = new TVector<IReactionCount>(reactionCounts),
                RecentReactions = recentReactions.Count > 0 ? new TVector<IMessagePeerReaction>(recentReactions) : null,
                TopReactors = BuildTopReactors(reactions, viewerUserId),
                ReactionsAsTags = reactionsAsTags,
                CanSeeList = !isChannel
            };
        }

        var messageReactions = BuildMessageReactions(e.RequestInfo.UserId);

        var ownerPeer = messageItem.OwnerPeer;
        // TUpdateMessageReactions carries no pts in MTProto; never fabricate or advance PTS here.
        const int pts = 0;

        Peer responsePeer;
        if (reactionsAsTags)
        {
            responsePeer = new Peer(PeerType.User, ownerPeer.PeerId);
        }
        else if (messageItem.ToPeer.PeerType is PeerType.Channel or PeerType.Chat)
        {
            responsePeer = messageItem.ToPeer;
        }
        else
        {
            responsePeer = messageItem.IsOut
                ? messageItem.ToPeer
                : (messageItem.SenderUserId == 0 ? ownerPeer : new Peer(PeerType.User, messageItem.SenderUserId));
        }

        var updateReactions = new TUpdateMessageReactions
        {
            Peer = responsePeer.ToPeer(),
            MsgId = messageItem.MessageId,
            Reactions = messageReactions
        };

        var updateItems = new TVector<IUpdate>(updateReactions);
        if (reactionsAsTags)
        {
            updateItems.Add(new TUpdateSavedReactionTags());
        }

        var channelIds = reactions.Where(r => !isChannel && !r.IsPaid && r.SendAsChannelId.HasValue)
            .Select(r => r.SendAsChannelId!.Value).Distinct().ToList();
        var updates = new TUpdates
        {
            Updates = updateItems,
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(await chatConverterService.GetChannelListAsync(e.RequestInfo, channelIds)),
            Date = DateTime.UtcNow.ToTimestamp(),
            Seq = 0
        };

        if (!e.Bulk)
            await SendRpcMessageToClientAsync(e.RequestInfo, updates, ownerPeer.PeerId, pts, ownerPeer.PeerType);

        if (reactionsAsTags)
        {
            await PushUpdatesToPeerAsync(
                new Peer(PeerType.User, ownerPeer.PeerId),
                updates,
                excludeAuthKeyId: e.RequestInfo.PermAuthKeyId,
                pts: pts);
            return;
        }

        await TryIncrementUnreadReactionsAsync(e, messageItem, isChannel);
        await NotifyBotsAsync(e, messageItem, isChannel);

        var toPeer = messageItem.ToPeer;
        if (toPeer.PeerType == PeerType.User)
        {
            // For outbox PM messages (Out=true), the inbox event already handles both sides.
            // Only push to the other party from the inbox event (Out=false) to avoid duplicates.
            if (messageItem.IsOut)
                return;

            var otherUserId = messageItem.SenderUserId == e.RequestInfo.UserId
                ? toPeer.PeerId
                : messageItem.SenderUserId;

            // Get the outbox MessageId at the sender's side
            var inboxReadModel = await queryProcessor.ProcessAsync(
                new GetMessageByPeerIdAndMessageIdQuery(ownerPeer.PeerId, messageItem.MessageId)) as IMessageReadModel;
            var outboxMsgId = inboxReadModel?.SenderMessageId > 0
                ? inboxReadModel.SenderMessageId
                : messageItem.MessageId;

            // The other user (sender of the original message) sees peer = the reactor (ownerPeer)
            var otherPeer = new Peer(PeerType.User, otherUserId);
            var otherUpdate = new TUpdateMessageReactions
            {
                Peer = ownerPeer.ToPeer(),
                MsgId = outboxMsgId,
                Reactions = BuildMessageReactions(otherUserId)
            };
            var otherUpdates = new TUpdates
            {
                Updates = new TVector<IUpdate>(otherUpdate),
                Users = new TVector<IUser>(),
                Chats = new TVector<IChat>(),
                Date = DateTime.UtcNow.ToTimestamp(),
                Seq = 0
            };
            PushData? notification = null;
            var added = e.Reactions.FirstOrDefault(r => r.UserId == e.RequestInfo.UserId && !r.IsPaid &&
                !string.IsNullOrEmpty(r.Emoticon) && !e.OldReactions.Any(old => old.UserId == r.UserId && old.Emoticon == r.Emoticon));
            if (pushBuilder != null && added != null && otherUserId != e.RequestInfo.UserId)
            {
                notification = pushBuilder.BuildReaction(otherUserId,
                    messageItem with { MessageId = outboxMsgId, ToPeer = ownerPeer },
                    await pushBuilder.GetDisplayNameAsync(e.RequestInfo.UserId), added.Emoticon!);
            }
            await PushUpdatesToPeerAsync(otherPeer, otherUpdates,
                pushData: notification,
                excludeAuthKeyId: e.RequestInfo.PermAuthKeyId,
                pts: pts);
        }
        else if (toPeer.PeerType == PeerType.Channel || toPeer.PeerType == PeerType.Chat)
        {
            var channelUpdate = new TUpdateMessageReactions
            {
                Peer = toPeer.ToPeer(),
                MsgId = messageItem.MessageId,
                // One payload reaches every member, so it is built for no particular viewer: the
                // per-viewer flags stay unset and clients refresh them via messages.getMessagesReactions.
                Reactions = BuildMessageReactions(0)
            };
            // The fan-out has no recipient-specific access hash or membership information.
            var chats = await chatConverterService.GetChannelListAsync(RequestInfo.Empty, channelIds);
            foreach (var chat in chats.OfType<TChannel>())
            {
                MinConstructorReducer.ReduceChannel(chat);
                chat.AccessHash = null;
            }

            var channelUpdates = new TUpdates
            {
                Updates = new TVector<IUpdate>(channelUpdate),
                Users = new TVector<IUser>(),
                Chats = new TVector<IChat>(chats),
                Date = DateTime.UtcNow.ToTimestamp(),
                Seq = 0
            };
            await PushUpdatesToPeerAsync(toPeer, channelUpdates,
                excludeAuthKeyId: e.Bulk ? 0 : e.RequestInfo.PermAuthKeyId,
                pts: pts);
        }
    }

    /// <summary>
    /// Raises the unread reaction badge on the message author's dialog when somebody else reacts, and
    /// lowers it when the last such reaction is taken back. Cleared by messages.readReactions.
    /// See https://corefork.telegram.org/api/reactions
    /// </summary>
    private async Task TryIncrementUnreadReactionsAsync(MessageReactionsUpdatedEvent e, MessageItem messageItem,
        bool isBroadcast)
    {
        // A broadcast post belongs to the channel, not to the admin who wrote it, and its reactions are
        // anonymous (recent_reactions is never sent). Counting them left a badge on the admin's dialog
        // that Android can never clear: it only decrements when a visible message carries an unread
        // messagePeerReaction (ChatActivity / ChatMessageCell.checkUnreadReactions).
        if (isBroadcast)
        {
            return;
        }

        var authorUserId = messageItem.SenderUserId;

        // Reacting to your own message, or to a message with no human author, raises no badge.
        if (authorUserId == 0 || (e.ModeratedPeer == null && authorUserId == e.RequestInfo.UserId))
        {
            return;
        }

        // A private-chat reaction updates both copies of the message (SendReactionHandler), so this
        // runs twice. Only the author's own copy counts: it carries the author's message id, which is
        // what messages.getUnreadReactions returns, and counting both copies raised the badge by two.
        if (messageItem.ToPeer.PeerType == PeerType.User && messageItem.OwnerPeer.PeerId != authorUserId)
        {
            return;
        }

        var dialogPeer = messageItem.ToPeer.PeerType == PeerType.User
            ? new Peer(PeerType.User, e.RequestInfo.UserId)
            : messageItem.ToPeer;
        var dialogId = DialogId.Create(authorUserId, dialogPeer);

        try
        {
            // The badge counts messages that still carry someone else's reaction; the aggregate
            // ignores repeats and removals of messages it is not counting.
            if (e.Reactions.Any(r => r.UserId != authorUserId))
            {
                if (e.ModeratedPeer == null)
                    await commandBus.PublishAsync(new CreateUnreadReactionCommand(dialogId, messageItem.MessageId));
            }
            else
            {
                await commandBus.PublishAsync(new RemoveUnreadReactionCommand(dialogId, messageItem.MessageId));
            }
        }
        catch (DomainError)
        {
            // No dialog aggregate yet (for example a legacy chat): the badge is best-effort.
        }
    }

    /// <summary>
    /// Delivers reaction updates to bots that are members of the chat. Bots in groups and private
    /// chats see who reacted (updateBotMessageReaction); in broadcast channels, where the reaction
    /// list is hidden, they only get anonymous counters (updateBotMessageReactions).
    /// See https://corefork.telegram.org/api/reactions
    /// </summary>
    private async Task NotifyBotsAsync(MessageReactionsUpdatedEvent e, MessageItem messageItem, bool isBroadcast)
    {
        var botUserIds = await GetBotMemberIdsAsync(messageItem);
        if (botUserIds.Count == 0)
        {
            return;
        }

        var peer = messageItem.ToPeer.ToPeer();
        var date = DateTime.UtcNow.ToTimestamp();

        if (isBroadcast)
        {
            var reactionCounts = e.Reactions
                .GroupBy(r => r.GetReactionId())
                .Select(g => (IReactionCount)new TReactionCount
                {
                    Reaction = ToReaction(g.First()),
                    Count = g.Sum(r => r.Count)
                })
                .ToList();

            foreach (var botUserId in botUserIds)
            {
                await botUpdatesSender.PushUpdateToBotAsync(botUserId, qts => new TUpdateBotMessageReactions
                {
                    Peer = peer,
                    MsgId = messageItem.MessageId,
                    Date = date,
                    Reactions = new TVector<IReactionCount>(reactionCounts),
                    Qts = qts
                });
            }

            return;
        }

        // Paid reactions are excluded: they may be anonymous and are not part of the public list.
        bool Affected(Reaction r) => !r.IsPaid && (e.ModeratedPeer != null
            ? r.GetVisiblePeer() == e.ModeratedPeer : r.UserId == e.RequestInfo.UserId);
        var before = e.OldReactions.Where(Affected).ToList();
        var after = e.Reactions.Where(Affected).ToList();
        // Switching identity removes the previous peer's reactions and adds the new peer's.
        foreach (var actor in before.Concat(after).Select(r => r.GetVisiblePeer()).Distinct())
        {
            var oldReactions = before.Where(r => r.GetVisiblePeer() == actor).Select(ToReaction).ToList();
            var newReactions = after.Where(r => r.GetVisiblePeer() == actor).Select(ToReaction).ToList();
            if (oldReactions.Select(r => r.GetReactionId()).SequenceEqual(newReactions.Select(r => r.GetReactionId())))
                continue;

            foreach (var botUserId in botUserIds)
            {
                await botUpdatesSender.PushUpdateToBotAsync(botUserId, qts => new TUpdateBotMessageReaction
                {
                    Peer = peer,
                    MsgId = messageItem.MessageId,
                    Date = date,
                    Actor = actor.ToPeer(),
                    OldReactions = new TVector<IReaction>(oldReactions),
                    NewReactions = new TVector<IReaction>(newReactions),
                    Qts = qts
                });
            }
        }
    }

    private async Task<List<long>> GetBotMemberIdsAsync(MessageItem messageItem)
    {
        switch (messageItem.ToPeer.PeerType)
        {
            case PeerType.Channel:
            {
                var channel = await channelAppService.GetAsync(messageItem.ToPeer.PeerId);
                return channel?.Bots?.Distinct().ToList() ?? [];
            }

            // In a private chat the counterparty may itself be a bot.
            case PeerType.User:
            {
                var counterpartyUserId = messageItem.ToPeer.PeerId;
                return peerHelper.IsBotUser(counterpartyUserId) ? [counterpartyUserId] : [];
            }

            default:
                return [];
        }
    }

    private static IReaction ToReaction(Reaction reaction)
    {
        return reaction.IsPaid
            ? new TReactionPaid()
            : string.IsNullOrEmpty(reaction.Emoticon)
                ? new TReactionCustomEmoji { DocumentId = reaction.CustomEmojiDocumentId!.Value }
                : new TReactionEmoji { Emoticon = reaction.Emoticon };
    }

    /// <summary>
    /// Builds the paid reaction leaderboard for one viewer.
    /// See https://corefork.telegram.org/api/reactions#paid-reactions
    /// </summary>
    private static TVector<IMessageReactor>? BuildTopReactors(List<Reaction> reactions, long viewerUserId)
    {
        var paidReactions = reactions.Where(r => r.IsPaid).ToList();
        if (paidReactions.Count == 0)
        {
            return null;
        }

        var reactors = paidReactions
            .GroupBy(r => r.UserId)
            .Select(g =>
            {
                var anonymous = g.Any(r => r.Anonymous);
                var peerId = g.Select(r => r.AnonymousPeerId).FirstOrDefault(id => id != 0);
                return new TMessageReactor
                {
                    Anonymous = anonymous,
                    My = g.Key == viewerUserId,
                    PeerId = anonymous
                        ? null
                        : peerId != 0
                            ? new TPeerChannel { ChannelId = peerId }
                            : new TPeerUser { UserId = g.Key },
                    Count = g.Sum(r => r.Count)
                };
            })
            .OrderByDescending(r => r.Count)
            .ToList();

        for (var i = 0; i < reactors.Count && i < 3; i++)
        {
            reactors[i].Top = true;
        }

        return new TVector<IMessageReactor>(reactors.Cast<IMessageReactor>());
    }
}
