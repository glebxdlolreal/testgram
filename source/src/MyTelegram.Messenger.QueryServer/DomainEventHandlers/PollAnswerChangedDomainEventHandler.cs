using MyTelegram.Domain.Aggregates.Poll;

namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

/// <summary>
/// Broadcasts <c>updateMessagePoll</c> when the answer list of an open poll changes, so clients
/// re-render the options. The poll object itself is included: the change is to the answers, not
/// just the tallies.
/// </summary>
public class PollAnswerChangedDomainEventHandler(
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IAckCacheService ackCacheService,
    IQueryProcessor queryProcessor,
    IPollConverterService pollConverterService)
    :
        DomainEventHandlerBase(objectMessageSender, commandBus, idGenerator, ackCacheService),
        ISubscribeSynchronousTo<PollAggregate, PollId, PollAnswerAddedEvent>,
        ISubscribeSynchronousTo<PollAggregate, PollId, PollAnswerRemovedEvent>
{
    public Task HandleAsync(IDomainEvent<PollAggregate, PollId, PollAnswerAddedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        return PushPollUpdatesAsync(domainEvent.AggregateEvent.RequestInfo, domainEvent.AggregateEvent.PollId, domainEvent.AggregateEvent.ToPeer,
            cancellationToken);
    }

    public Task HandleAsync(IDomainEvent<PollAggregate, PollId, PollAnswerRemovedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        return PushPollUpdatesAsync(domainEvent.AggregateEvent.RequestInfo, domainEvent.AggregateEvent.PollId, domainEvent.AggregateEvent.ToPeer,
            cancellationToken);
    }

    private async Task PushPollUpdatesAsync(RequestInfo request, long pollId, Peer toPeer, CancellationToken cancellationToken)
    {
        var pollReadModel = await queryProcessor.ProcessAsync(new GetPollQuery(pollId), cancellationToken);
        if (pollReadModel == null)
        {
            var error = RpcErrors.RpcErrors400.MessageIdInvalid;
            await SendRpcMessageToClientAsync(request, new TRpcError { ErrorCode = error.ErrorCode, ErrorMessage = error.Message });
            return;
        }

        var creator = pollReadModel.CreatorUserId ?? 0;
        var isPrivate = toPeer.PeerType == PeerType.User && creator > 0;
        async Task<IUpdates> ForUser(long userId)
        {
            var owner = toPeer.PeerType == PeerType.Channel ? toPeer.PeerId : userId;
            var peer = isPrivate && userId == toPeer.PeerId ? new Peer(PeerType.User, creator) : toPeer;
            var msgId = await queryProcessor.ProcessAsync(new GetMessageIdByPollIdQuery(owner, pollId), cancellationToken);
            return pollConverterService.ToPollUpdates(pollReadModel, [], peer: peer, msgId: msgId,
                selfUserId: userId, includePoll: true);
        }

        var response = await ForUser(request.UserId);
        await SendRpcMessageToClientAsync(request, response);
        if (isPrivate)
        {
            await PushMessageToPeerAsync(new Peer(PeerType.User, request.UserId), response, request.PermAuthKeyId);
            var other = request.UserId == creator ? toPeer.PeerId : creator;
            if (other != request.UserId)
                await PushMessageToPeerAsync(new Peer(PeerType.User, other), await ForUser(other));
            return;
        }
        // Never broadcast the author's personalized results to channel members.
        await PushMessageToPeerAsync(toPeer, await ForUser(0), excludeAuthKeyId: request.PermAuthKeyId);
    }
}
