namespace MyTelegram.Domain.Sagas;

public class UpdateUserNameSaga(UpdateUserNameSagaId id, IEventStore eventStore)
    : MyInMemoryAggregateSaga<UpdateUserNameSaga, UpdateUserNameSagaId, UpdateUserNameSagaLocator>(id, eventStore),
        ISagaIsStartedBy<UserNameAggregate, UserNameId, UserNameChangedEvent>,
        ISagaHandles<UserAggregate, UserId, UserNameUpdatedEvent>,
        ISagaHandles<ChannelAggregate, ChannelId, ChannelUserNameChangedEvent>,
        IApply<UpdateUserNameStartedSagaEvent>
{
    public void Apply(UpdateUserNameStartedSagaEvent aggregateEvent)
    {
    }

    public Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelUserNameChangedEvent> domainEvent,
        ISagaContext sagaContext,
        CancellationToken cancellationToken)
    {
        ReleaseOldUserName(domainEvent.AggregateEvent.OldUserName, domainEvent.AggregateEvent.UserName,
            domainEvent.AggregateEvent.ChannelId.ToChannelPeer());

        return CompleteAsync(cancellationToken);
    }

    public Task HandleAsync(IDomainEvent<UserAggregate, UserId, UserNameUpdatedEvent> domainEvent,
        ISagaContext sagaContext,
        CancellationToken cancellationToken)
    {
        ReleaseOldUserName(domainEvent.AggregateEvent.OldUserName, domainEvent.AggregateEvent.UserItem.UserName,
            domainEvent.AggregateEvent.UserItem.UserId.ToUserPeer());

        return CompleteAsync(cancellationToken);
    }

    public Task HandleAsync(IDomainEvent<UserNameAggregate, UserNameId, UserNameChangedEvent> domainEvent, ISagaContext sagaContext, CancellationToken cancellationToken)
    {
        var aggregateEvent = domainEvent.AggregateEvent;
        // Emit a saga event so EventFlow marks the saga non-new and delivers owner ISagaHandles events.
        Emit(new UpdateUserNameStartedSagaEvent());

        switch (aggregateEvent.Peer.PeerType)
        {
            case PeerType.User:
                {
                    var command = new UpdateUserNameCommand2(UserId.Create(aggregateEvent.Peer.PeerId),
                        aggregateEvent.RequestInfo,
                        aggregateEvent.UserName ?? string.Empty
                    );
                    Publish(command);
                }
                break;

            case PeerType.Channel:
                {
                    var command = new UpdateChannelUserNameCommand(ChannelId.Create(aggregateEvent.Peer.PeerId),
                        aggregateEvent.RequestInfo,
                        aggregateEvent.UserName ?? string.Empty
                    );
                    Publish(command);
                }
                break;
        }

        // The old username is released only after the owner aggregate updates (in the ISagaHandles
        // handlers above), using the owner aggregate's authoritative old value.
        return Task.CompletedTask;
    }

    private void ReleaseOldUserName(string? oldUserName, string? newUserName, Peer ownerPeer)
    {
        if (string.IsNullOrEmpty(oldUserName) ||
            string.Equals(oldUserName, newUserName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Publish(new DeleteUserNameCommand(UserNameId.Create(oldUserName), ownerPeer));
    }
}
