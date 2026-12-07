namespace MyTelegram.Domain.Aggregates.Channel;


public class ChannelMemberState : AggregateState<ChannelMemberAggregate, ChannelMemberId, ChannelMemberState>,
    IApply<ChannelMemberCreatedEvent>,
    IApply<ChannelCreatorCreatedEvent>,
    //IApply<ChannelMemberJoinedEvent>,
    IApply<ChannelMemberBannedRightsChangedEvent>,
    IApply<ChannelMemberLeftEvent>,
    IApply<ChannelMemberLeftEvent2>,
    IApply<ChannelAdminEditedEvent2>,
    IApply<ChannelMemberRankEditedEvent>,
    IApply<ChannelMemberSubscriptionExtendedEvent>
{
    public bool Banned { get; private set; }

    public ChatBannedRights? BannedRights { get; private set; }

    public bool Kicked { get; private set; }
    public long KickedBy { get; private set; }
    public bool Left { get; private set; }
    public bool IsBot { get; private set; }
    public bool Broadcast { get; private set; }
    public bool IsAdmin { get; private set; }
    public int UntilDate { get; private set; }

    public void Apply(ChannelCreatorCreatedEvent aggregateEvent)
    {
    }

    public void Apply(ChannelMemberBannedRightsChangedEvent aggregateEvent)
    {
        BannedRights = aggregateEvent.BannedRights;
        UntilDate = aggregateEvent.BannedRights.UntilDate;
        Kicked = aggregateEvent.Kicked;
        KickedBy = aggregateEvent.KickedBy;
        Left = aggregateEvent.Left;
        Banned = aggregateEvent.Banned;
        IsAdmin = false;
    }

    public void Apply(ChannelMemberCreatedEvent aggregateEvent)
    {
        Kicked = aggregateEvent.Kicked;
        KickedBy = aggregateEvent.KickedBy;
        Left = false;
        BannedRights = aggregateEvent.BannedRights;
        UntilDate = aggregateEvent.UntilDate;
        Banned = aggregateEvent.BannedRights != null &&
                 aggregateEvent.BannedRights.ToIntValue() != ChatBannedRights.CreateDefaultBannedRights().ToIntValue();
        IsBot = aggregateEvent.IsBot;
        Broadcast = aggregateEvent.IsBroadcast;
    }

    //public void Apply(ChannelMemberJoinedEvent aggregateEvent)
    //{
    //}

    public void Apply(ChannelMemberLeftEvent aggregateEvent)
    {
        Left = true;
    }

    public void LoadSnapshot(ChannelMemberSnapshot snapshot)
    {
        BannedRights = snapshot.BannedRights;
        Kicked = snapshot.Kicked;
        KickedBy = snapshot.KickedBy;
        Left = snapshot.Left;
        Banned = snapshot.Banned;
        IsBot = snapshot.IsBot;
        Broadcast = snapshot.Broadcast;
        UntilDate = snapshot.UntilDate;
        IsAdmin = snapshot.IsAdmin;
    }

    public void Apply(ChannelMemberLeftEvent2 aggregateEvent)
    {
        Left = true;
    }

    // The subscription period lives on the read model only; the aggregate emits the event so
    // channel.subscription_until_date can follow a renewal.
    public void Apply(ChannelMemberSubscriptionExtendedEvent aggregateEvent)
    {
    }

    public void Apply(ChannelAdminEditedEvent2 aggregateEvent)
    {
        IsAdmin = aggregateEvent.IsAdmin;
    }

    // The tag lives on the read model only; the aggregate emits the event so channelParticipant.rank
    // and message.from_rank can follow it. See https://corefork.telegram.org/api/rank
    public void Apply(ChannelMemberRankEditedEvent aggregateEvent)
    {
    }
}
