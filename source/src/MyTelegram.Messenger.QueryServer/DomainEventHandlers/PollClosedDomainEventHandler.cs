using MyTelegram.Domain.Aggregates.Poll;

namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

/// <summary>
/// Broadcasts <c>updateMessagePoll</c> when a poll is closed, so every member's client stops
/// accepting votes and reveals the final results. Fires for both a manual stop (an edit with
/// <c>poll.closed = true</c>) and an automatic close at the poll's deadline.
/// </summary>
public class PollClosedDomainEventHandler(
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IAckCacheService ackCacheService,
    IQueryProcessor queryProcessor,
    IPollConverterService pollConverterService)
    :
        DomainEventHandlerBase(objectMessageSender, commandBus, idGenerator, ackCacheService),
        ISubscribeSynchronousTo<PollAggregate, PollId, PollClosedEvent>
{
    public async Task HandleAsync(IDomainEvent<PollAggregate, PollId, PollClosedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var pollReadModel = await queryProcessor
            .ProcessAsync(new GetPollQuery(domainEvent.AggregateEvent.PollId), cancellationToken);
        if (pollReadModel == null)
        {
            return;
        }

        var toPeer = domainEvent.AggregateEvent.ToPeer;
        var msgId = await queryProcessor.ProcessAsync(
            new GetMessageIdByPollIdQuery(toPeer.PeerId, pollReadModel.PollId), cancellationToken);

        // The full poll is included (not just results) because the closed flag lives on the
        // poll itself. Results stay min: this copy goes to every member alike, so it carries
        // no per-user chosen state.
        var creatorUserId = pollReadModel.CreatorUserId ?? 0;
        var updates = pollConverterService.ToPollUpdates(pollReadModel, [], peer: toPeer, msgId: msgId,
            includePoll: true);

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
                var otherPeer = userId == creatorUserId || creatorUserId == 0
                    ? toPeer : new Peer(PeerType.User, creatorUserId);
                var localId = userId == toPeer.PeerId ? msgId : await queryProcessor.ProcessAsync(
                    new GetMessageIdByPollIdQuery(userId, pollReadModel.PollId), cancellationToken);
                var userUpdates = pollConverterService.ToPollUpdates(pollReadModel, [], peer: otherPeer,
                    msgId: localId, selfUserId: userId, includePoll: true);
                await PushMessageToPeerAsync(new Peer(PeerType.User, userId), userUpdates);
            }
        }
        else if (creatorUserId != 0 && (pollReadModel.HideResultsUntilClose ||
                 MyTelegram.Converters.PollResultsBuilder.CanViewStats(pollReadModel, creatorUserId)))
        {
            await PushMessageToPeerAsync(toPeer, updates, excludeUserIds: [creatorUserId]);
            var updatesForCreator = pollConverterService.ToPollUpdates(pollReadModel, [], peer: toPeer, msgId: msgId,
                selfUserId: creatorUserId, includePoll: true);
            await PushMessageToPeerAsync(new Peer(PeerType.User, creatorUserId), updatesForCreator);
        }
        else
        {
            await PushMessageToPeerAsync(toPeer, updates);
        }
    }
}
