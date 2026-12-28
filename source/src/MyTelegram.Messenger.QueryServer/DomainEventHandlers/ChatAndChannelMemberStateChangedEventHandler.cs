namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

public class ChatAndChannelMemberStateChangedEventHandler(IEventBus eventBus,
    MyTelegram.Messenger.Services.Bots.IWelcomeDelivery welcome) :
    ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelCreatedEvent>,
    ISubscribeSynchronousTo<ChannelMemberAggregate, ChannelMemberId, ChannelMemberCreatedEvent>,
    //ISubscribeSynchronousTo<ChannelMemberAggregate, ChannelMemberId, ChannelMemberJoinedEvent>,
    ISubscribeSynchronousTo<ChannelMemberAggregate, ChannelMemberId, ChannelMemberBannedRightsChangedEvent>,
    ISubscribeSynchronousTo<ChannelMemberAggregate, ChannelMemberId, ChannelMemberLeftEvent>,
    ISubscribeSynchronousTo<ChannelMemberAggregate, ChannelMemberId, ChannelMemberLeftEvent2>
{
    public Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelCreatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        return eventBus.PublishAsync(new ChannelMemberChangedEvent(domainEvent.AggregateEvent.ChannelId,
            MemberStateChangeType.Add,
            [domainEvent.AggregateEvent.CreatorId]));
    }

    public Task HandleAsync(
        IDomainEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberBannedRightsChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        //var memberStateChangeType = MemberStateChangeType.None;
        //if (domainEvent.AggregateEvent.BannedRights.ViewMessages)
        //{
        //    memberStateChangeType = MemberStateChangeType.Remove;
        //}
        //else if (domainEvent.AggregateEvent.RemovedFromKicked)
        //{
        //    memberStateChangeType = MemberStateChangeType.Add;
        //}

        return eventBus.PublishAsync(new ChannelMemberBannedEvent(domainEvent.AggregateEvent.ChannelId,
            domainEvent.AggregateEvent.MemberUserId, domainEvent.AggregateEvent.BannedRights.ToIntValue(),
            domainEvent.AggregateEvent.BannedRights.UntilDate));
        //return eventBus.PublishAsync(new ChannelMemberChangedEvent(domainEvent.AggregateEvent.ChannelId,
        //    memberStateChangeType,
        //    [domainEvent.AggregateEvent.MemberUserId]));
    }

    public async Task HandleAsync(
        IDomainEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberCreatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var member = domainEvent.AggregateEvent;
        await eventBus.PublishAsync(new ChannelMemberChangedEvent(member.ChannelId,
            MemberStateChangeType.Add, [member.UserId]));
        await welcome.DeliverAsync(member.ChannelId, member.UserId);
    }

    //public Task HandleAsync(IDomainEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberJoinedEvent> domainEvent,
    //    CancellationToken cancellationToken)
    //{
    //    return eventBus.PublishAsync(new ChannelMemberChangedEvent(domainEvent.AggregateEvent.ChannelId,
    //        MemberStateChangeType.Add,
    //        new[] { domainEvent.AggregateEvent.MemberUserId }));
    //}

    public Task HandleAsync(IDomainEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberLeftEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        return eventBus.PublishAsync(new ChannelMemberChangedEvent(domainEvent.AggregateEvent.ChannelId,
            MemberStateChangeType.Remove,
            [domainEvent.AggregateEvent.MemberUserId]));
    }

    public Task HandleAsync(IDomainEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberLeftEvent2> domainEvent,
        CancellationToken cancellationToken)
    {
        return eventBus.PublishAsync(new ChannelMemberChangedEvent(domainEvent.AggregateEvent.ChannelId,
            MemberStateChangeType.Remove,
            [domainEvent.AggregateEvent.MemberUserId]));
    }
}
