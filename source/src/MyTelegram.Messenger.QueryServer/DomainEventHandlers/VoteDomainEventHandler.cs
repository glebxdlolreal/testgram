using MyTelegram.Domain.Aggregates.Updates;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Caching;

namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

public class VoteDomainEventHandler(
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IAckCacheService ackCacheService,
    IQueryProcessor queryProcessor,
    ISendVoteConverterService sendVoteConverterService,
    IPtsHelper ptsHelper,
    IBotQtsCounter? botQtsCounter = null,
    IUserConverterService? userConverterService = null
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
        var msgId = await queryProcessor.ProcessAsync(
            new GetMessageIdByPollIdQuery(toPeer.PeerId, pollReadModel.PollId), cancellationToken);

        var recentVoterPeerIds = await GetRecentVoterPeerIdsAsync(pollReadModel, cancellationToken);

        var voterUserId = domainEvent.AggregateEvent.RequestInfo.UserId;
        var excludeAuthKeyId = domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId;

        var selfUpdates = sendVoteConverterService.ToSelfUpdates(pollReadModel,
            chosenOptions,
            voterUserId,
            toPeer,
            msgId,
            recentVoterPeerIds);
        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, selfUpdates);

        await PushMessageToPeerAsync(new Peer(PeerType.User, voterUserId),
            selfUpdates,
            excludeAuthKeyId);

        var creatorUserId = pollReadModel.CreatorUserId ?? 0;
        var sendCreatorResultsSeparately = pollReadModel.HideResultsUntilClose &&
                                           creatorUserId != 0 &&
                                           creatorUserId != voterUserId;

        var updatesForMember = sendVoteConverterService.ToUpdates(pollReadModel, [], toPeer, msgId,
            recentVoterPeerIds);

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

                await PushMessageToPeerAsync(new Peer(PeerType.User, userId), updatesForMember);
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
            var updatesForCreator = sendVoteConverterService.ToUpdates(pollReadModel, [], toPeer, msgId,
                recentVoterPeerIds, selfUserId: creatorUserId);
            await PushMessageToPeerAsync(new Peer(PeerType.User, creatorUserId), updatesForCreator);
        }

        await SendPollVoteUpdateAsync(pollReadModel, domainEvent.AggregateEvent, cancellationToken);

        await BumpUnreadPollVotesAsync(pollReadModel, domainEvent.AggregateEvent, toPeer, msgId);
    }

    /// <summary>
    /// Raises the poll author's <c>unread_poll_votes_count</c> for this dialog. Anonymous polls
    /// are skipped: their votes are never shown individually, so there is nothing to read.
    /// </summary>
    private async Task BumpUnreadPollVotesAsync(
        IPollReadModel pollReadModel,
        VoteSagaCompletedSagaEvent aggregateEvent,
        Peer toPeer,
        int? msgId)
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
            msgId.Value));
    }

    /// <summary>
    /// Announces an individual vote via <c>updateMessagePollVote</c>. Only non-anonymous polls
    /// qualify — for an anonymous poll this update would expose who voted for what.
    /// </summary>
    private async Task SendPollVoteUpdateAsync(
        IPollReadModel pollReadModel,
        VoteSagaCompletedSagaEvent aggregateEvent,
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

        var voteUpdates = sendVoteConverterService.ToPollVoteUpdates(
            pollReadModel,
            new Peer(PeerType.User, aggregateEvent.VoterPeerId),
            aggregateEvent.ChosenOptions,
            qts);

        if (userConverterService != null && voteUpdates is TUpdates tVoteUpdates)
        {
            try
            {
                var voterUser = await userConverterService.GetUserAsync(
                    RequestInfo.Empty,
                    aggregateEvent.VoterPeerId,
                    skipSetContactProperties: false,
                    skipPrivacy: false);
                tVoteUpdates.Users.Add(voterUser);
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
                [aggregateEvent.VoterPeerId],
                null), cancellationToken);
        }

        await commandBus.PublishAsync(new UpdateQtsCommand(
            PtsId.Create(creatorUserId),
            creatorUserId,
            0,
            qts,
            globalSeqNo), cancellationToken);

        await objectMessageSender.PushMessageToPeerAsync(
            new Peer(PeerType.User, creatorUserId),
            voteUpdates,
            qts: qts,
            globalSeqNo: globalSeqNo);
    }

    private async Task<IReadOnlyCollection<long>?> GetRecentVoterPeerIdsAsync(
        IPollReadModel pollReadModel,
        CancellationToken cancellationToken)
    {
        if (!pollReadModel.PublicVoters)
        {
            return null;
        }

        var recentVoters = await queryProcessor.ProcessAsync(
            new GetRecentPollVotersQuery(pollReadModel.PollId, MyTelegramConsts.MaxPollRecentVoters),
            cancellationToken);

        return recentVoters.Select(p => p.VoterPeerId).Distinct().ToList();
    }
}
