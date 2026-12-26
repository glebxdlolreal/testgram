using MyTelegram.Domain.Aggregates.Updates;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Notifications;

namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

public class VoteDomainEventHandler(
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IAckCacheService ackCacheService,
    IQueryProcessor queryProcessor,
    ISendVoteConverterService sendVoteConverterService,
    IPtsHelper ptsHelper,
    IPeerHelper peerHelper,
    IChatConverterService chatConverterService,
    IBotQtsCounter? botQtsCounter = null,
    IUserConverterService? userConverterService = null,
    IReactionsNotifySettingsStore? voteSettings = null
    )
    :
        DomainEventHandlerBase(objectMessageSender, commandBus, idGenerator, ackCacheService),
        ISubscribeSynchronousTo<VoteSaga, VoteSagaId, VoteSagaCompletedSagaEvent>
{
    public async Task HandleAsync(IDomainEvent<VoteSaga, VoteSagaId, VoteSagaCompletedSagaEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var pollReadModel = await queryProcessor
            .ProcessAsync(new GetPollQuery(domainEvent.AggregateEvent.PollId), cancellationToken);
        if (pollReadModel == null)
        {
            return;
        }

        var toPeer = domainEvent.AggregateEvent.ToPeer;
        var chosenOptions = domainEvent.AggregateEvent.ChosenOptions.ToList();

        // Locating the message lets the update carry peer/msg_id instead of poll_id alone.
        var creatorUserId = pollReadModel.CreatorUserId ?? 0;
        var voterUserId = domainEvent.AggregateEvent.RequestInfo.UserId;
        var owner = toPeer.PeerType == PeerType.Channel ? toPeer.PeerId : voterUserId;
        var msgId = await queryProcessor.ProcessAsync(
            new GetMessageIdByPollIdQuery(owner, pollReadModel.PollId), cancellationToken);
        var creatorMsgId = toPeer.PeerType == PeerType.User && creatorUserId != 0 && owner != creatorUserId
            ? await queryProcessor.ProcessAsync(new GetMessageIdByPollIdQuery(creatorUserId, pollReadModel.PollId), cancellationToken)
            : msgId;
        var topic = toPeer.PeerType == PeerType.Channel && msgId.HasValue
            ? (await queryProcessor.ProcessAsync(new GetMessageByPeerIdAndMessageIdQuery(owner, msgId.Value), cancellationToken))?.TopMsgId
            : null;

        var recentVoterPeerIds = await GetRecentVoterPeerIdsAsync(pollReadModel, cancellationToken);

        var excludeAuthKeyId = domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId;

        var selfUpdates = sendVoteConverterService.ToSelfUpdates(pollReadModel,
            chosenOptions,
            voterUserId,
            toPeer.PeerType == PeerType.User && voterUserId != creatorUserId && creatorUserId > 0
                ? new Peer(PeerType.User, creatorUserId) : toPeer,
            msgId,
            recentVoterPeerIds);
        SetContext(selfUpdates, topic, false);
        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, selfUpdates);

        await PushMessageToPeerAsync(new Peer(PeerType.User, voterUserId),
            selfUpdates,
            excludeAuthKeyId);

        var sendCreatorResultsSeparately = (pollReadModel.HideResultsUntilClose || pollReadModel.PublicVoters ||
                                            MyTelegram.Converters.PollResultsBuilder.CanViewStats(pollReadModel, creatorUserId)) &&
                                           creatorUserId != 0 &&
                                           creatorUserId != voterUserId;

        var updatesForMember = sendVoteConverterService.ToUpdates(pollReadModel, [], toPeer, creatorMsgId,
            recentVoterPeerIds);
        SetContext(updatesForMember, topic, false);

        if (toPeer.PeerType == PeerType.User)
        {
            // In a private chat the poll belongs to both the sender (creator) and the receiver (toPeer).
            var userIds = new HashSet<long> { toPeer.PeerId };
            if (creatorUserId != 0)
            {
                userIds.Add(creatorUserId);
            }

            foreach (var userId in userIds)
            {
                if (userId == voterUserId || (sendCreatorResultsSeparately && userId == creatorUserId))
                {
                    continue;
                }

                var recipientUpdates = updatesForMember;
                if (userId != creatorUserId && creatorUserId > 0)
                {
                    var localId = await queryProcessor.ProcessAsync(
                        new GetMessageIdByPollIdQuery(userId, pollReadModel.PollId), cancellationToken);
                    recipientUpdates = sendVoteConverterService.ToUpdates(pollReadModel, [],
                        new Peer(PeerType.User, creatorUserId), localId, recentVoterPeerIds);
                }
                await PushMessageToPeerAsync(new Peer(PeerType.User, userId), recipientUpdates);
            }
        }
        else
        {
            var excludeUserIds = new List<long> { voterUserId };
            if (sendCreatorResultsSeparately)
            {
                excludeUserIds.Add(creatorUserId);
            }

            await PushMessageToPeerAsync(toPeer,
                updatesForMember,
                excludeAuthKeyId: excludeAuthKeyId,
                excludeUserIds: excludeUserIds);
        }

        if (sendCreatorResultsSeparately)
        {
            var updatesForCreator = sendVoteConverterService.ToUpdates(pollReadModel, [], toPeer, creatorMsgId,
                recentVoterPeerIds, selfUserId: creatorUserId);
            SetContext(updatesForCreator, topic, pollReadModel.PublicVoters && chosenOptions.Count > 0);
            await PushMessageToPeerAsync(new Peer(PeerType.User, creatorUserId), updatesForCreator);
        }

        await BumpUnreadPollVotesAsync(pollReadModel, domainEvent.AggregateEvent, toPeer, creatorMsgId, topic);
        await SendPollVoteUpdateAsync(pollReadModel, domainEvent.AggregateEvent, creatorMsgId, topic, cancellationToken);
    }

    private static void SetContext(IUpdates updates, int? topic, bool unread)
    {
        if (updates is not TUpdates batch) return;
        foreach (var update in batch.Updates.OfType<TUpdateMessagePoll>())
        {
            update.TopMsgId = topic;
            if (update.Results is TPollResults results) results.HasUnreadVotes = unread;
        }
    }

    /// <summary>
    /// Raises the poll author's <c>unread_poll_votes_count</c> for this dialog. Anonymous polls
    /// are skipped: their votes are never shown individually, so there is nothing to read.
    /// </summary>
    private async Task BumpUnreadPollVotesAsync(
        IPollReadModel pollReadModel,
        VoteSagaCompletedSagaEvent aggregateEvent,
        Peer toPeer,
        int? msgId, int? topic)
    {
        if (!pollReadModel.PublicVoters || pollReadModel.CreatorUserId == null || msgId == null)
        {
            return;
        }

        // A retraction removes a vote, and the author's own vote isn't news to them.
        if (aggregateEvent.ChosenOptions.Count == 0
            || pollReadModel.CreatorUserId == aggregateEvent.VoterPeerId)
        {
            return;
        }

        await commandBus.PublishAsync(new CreatePollVoteCommand(
            DialogId.Create(pollReadModel.CreatorUserId.Value, toPeer),
            msgId.Value, topic));
    }

    /// <summary>
    /// Announces an individual vote via <c>updateMessagePollVote</c>. Only non-anonymous polls
    /// qualify — for an anonymous poll this update would expose who voted for what.
    /// </summary>
    private async Task SendPollVoteUpdateAsync(
        IPollReadModel pollReadModel,
        VoteSagaCompletedSagaEvent aggregateEvent,
        int? creatorMsgId,
        int? topic,
        CancellationToken cancellationToken)
    {
        if (!pollReadModel.PublicVoters || pollReadModel.CreatorUserId == null)
        {
            return;
        }

        // A retraction carries no options; there is nothing to announce.
        if (aggregateEvent.ChosenOptions.Count == 0)
        {
            return;
        }

        var creatorUserId = pollReadModel.CreatorUserId.Value;

        // The voter's own client already got the full results above.
        if (creatorUserId == aggregateEvent.VoterPeerId)
        {
            return;
        }

        // qts sequenced via atomic Mongo counter and persisted so offline recipients recover missed
        // poll votes via updates.getDifference without qts gaps.
        var qts = botQtsCounter != null
            ? await botQtsCounter.NextAsync(creatorUserId)
            : (await ptsHelper.GetPtsForUserAsync(creatorUserId)).Qts + 1;
        await ptsHelper.IncrementQtsAsync(creatorUserId, qts);

        var voter = peerHelper.GetPeer(aggregateEvent.VoterPeerId);
        var voteUpdates = sendVoteConverterService.ToPollVoteUpdates(
            pollReadModel,
            voter,
            aggregateEvent.ChosenOptions,
            qts);

        if (voteUpdates is TUpdates tVoteUpdates)
        {
            var recipient = RequestInfo.Empty with { UserId = creatorUserId };
            try
            {
                if (voter.PeerType == PeerType.Channel)
                {
                    tVoteUpdates.Chats.AddRange(await chatConverterService.GetChannelListAsync(recipient, [voter.PeerId]));
                }
                else if (userConverterService != null)
                {
                    tVoteUpdates.Users.Add(await userConverterService.GetUserAsync(recipient, voter.PeerId,
                        skipSetContactProperties: false, skipPrivacy: false));
                }
            }
            catch
            {
            }
        }

        var globalSeqNo = await idGenerator.NextLongIdAsync(IdType.GlobalSeqNo, cancellationToken: cancellationToken);
        var now = DateTime.UtcNow.ToTimestamp();
        if (voteUpdates is TUpdates persistedUpdates)
        {
            await commandBus.PublishAsync(new CreateUpdatesCommand(
                UpdatesId.New,
                creatorUserId,
                null,
                null,
                null,
                null,
                UpdatesType.BotQtsUpdates,
                0,
                qts,
                now,
                globalSeqNo,
                persistedUpdates.Updates.ToArray(),
                voter.PeerType == PeerType.User ? [voter.PeerId] : null,
                voter.PeerType == PeerType.Channel ? [voter.PeerId] : null), cancellationToken);
        }

        await commandBus.PublishAsync(new UpdateQtsCommand(
            PtsId.Create(creatorUserId),
            creatorUserId,
            0,
            qts,
            globalSeqNo), cancellationToken);

        // Poll preferences affect device notifications, never delivery of the durable qts update.
        PushData? notification = null;
        if (voteSettings != null && creatorMsgId.HasValue)
        {
            var settings = await voteSettings.GetAsync(creatorUserId, cancellationToken);
            var actor = aggregateEvent.VoterPeerId;
            if (settings.PollVotesNotifyFrom == "All" ||
                settings.PollVotesNotifyFrom == "Contacts" &&
                (await queryProcessor.ProcessAsync(new GetContactUserIdListByTargetUserIdListQuery(
                    creatorUserId, [actor]), cancellationToken)).Contains(actor))
            {
                var peer = aggregateEvent.ToPeer;
                // No poll-vote localization key exists in the supported push vocabulary.
                var custom = new PushNotificationCustomData
                {
                    MsgId = creatorMsgId, TopMsgId = topic,
                    ChannelId = peer.PeerType == PeerType.Channel ? peer.PeerId : null,
                    ChatId = peer.PeerType == PeerType.Chat ? peer.PeerId : null,
                    FromId = peer.PeerType == PeerType.User ? peer.PeerId : null,
                    Silent = settings.SoundType == "None"
                };
                notification = new PushData(PushNotificationTypes.LockedMessage, [], creatorUserId,
                    custom, settings.SoundType == "None" ? null : "default");
            }
        }
        await objectMessageSender.PushMessageToPeerAsync(
            new Peer(PeerType.User, creatorUserId),
            voteUpdates,
            qts: qts,
            globalSeqNo: globalSeqNo,
            pushData: notification);
    }

    private async Task<IReadOnlyCollection<long>?> GetRecentVoterPeerIdsAsync(
        IPollReadModel pollReadModel,
        CancellationToken cancellationToken)
    {
        if (!pollReadModel.PublicVoters)
        {
            return null;
        }

        return await queryProcessor.ProcessAsync(
            new GetRecentPollVotersQuery(pollReadModel.PollId, MyTelegramConsts.MaxPollRecentVoters),
            cancellationToken);
    }
}
