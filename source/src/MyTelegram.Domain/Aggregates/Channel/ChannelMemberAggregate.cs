namespace MyTelegram.Domain.Aggregates.Channel;

[EnableAutoGeneration]
public class ChannelMemberAggregate : SnapshotAggregateRoot<ChannelMemberAggregate, ChannelMemberId, ChannelMemberSnapshot>
{
    private readonly ChannelMemberState _state = new();

    public ChannelMemberAggregate(ChannelMemberId id) : base(id, SnapshotEveryFewVersionsStrategy.Default)
    {
        Register(_state);
    }

    public void EditChannelAdmin2(RequestInfo requestInfo, long channelId, long userId, int adminRights, string rank)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        var isAdmin = adminRights != 0;
        Emit(new ChannelAdminEditedEvent2(requestInfo, channelId, userId, adminRights, rank, isAdmin));
    }

    /// <summary>
    /// Changes the tag (rank) shown next to a member's name. Unlike <see cref="EditChannelAdmin2"/>
    /// this touches nothing but the tag, so an ordinary member can carry one without becoming an
    /// admin. See https://corefork.telegram.org/api/rank
    /// </summary>
    public void EditMemberRank(RequestInfo requestInfo, long channelId, long userId, string rank, string prevRank)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new ChannelMemberRankEditedEvent(requestInfo, channelId, userId, rank, prevRank));
    }

    public void CreateChannelMember(
        RequestInfo requestInfo,
        long channelId,
        long userId,
        long inviterId,
        int date,
        bool isBot,
        long? chatInviteId,
        bool isBroadcast,
        int? subscriptionUntilDate,
        ChatJoinType chatJoinType = ChatJoinType.InvitedByAdmin
        )
    {
        // Kicked user can not join channel by himself until the ban expires (until_date 0 means forever).
        // See https://corefork.telegram.org/api/rights
        var banExpired = _state.BannedRights?.IsExpired(date) == true;
        if (_state.Kicked && !banExpired && userId == inviterId)
        {
            //ThrowHelper.ThrowUserFriendlyException(RpcErrorMessages.ChannelPrivate);
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        if (!IsNew && !_state.Left)
        {
            //ThrowHelper.ThrowUserFriendlyException(RpcErrorMessages.UserAlreadyParticipant);
            RpcErrors.RpcErrors400.UserAlreadyParticipant.ThrowRpcError();
        }
        var isRejoin = !IsNew;
        var preserveRestrictions = !_state.Kicked
            && _state.BannedRights != null
            && !_state.BannedRights.ViewMessages
            && !banExpired;
        var bannedRights = preserveRestrictions ? _state.BannedRights : null;
        var untilDate = preserveRestrictions ? _state.BannedRights!.UntilDate : 0;
        var kicked = false;
        var kickedBy = preserveRestrictions ? _state.KickedBy : 0;
        Emit(new ChannelMemberCreatedEvent(
            requestInfo,
            channelId,
            userId,
            inviterId,
            date,
            isRejoin,
            bannedRights,
            isBot,
            chatInviteId,
            chatJoinType,
            isBroadcast,
            subscriptionUntilDate,
            untilDate,
            kicked,
            kickedBy
            ));
    }

    /// <summary>
    /// Pushes the paid-for period of a Telegram Star subscription bought through a paid invite
    /// link forward, so channel.subscription_until_date keeps matching the charged subscription.
    /// See https://corefork.telegram.org/api/invites#paid-invite-links
    /// </summary>
    public void ExtendChannelMemberSubscription(RequestInfo requestInfo,
        long channelId,
        long userId,
        int subscriptionUntilDate)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new ChannelMemberSubscriptionExtendedEvent(requestInfo, channelId, userId, subscriptionUntilDate));
    }

    public void CreateChannelCreator(RequestInfo requestInfo,
        long channelId,
        long userId,
        int date,
        bool isBroadcast
        )
    {
        Specs.AggregateIsNew.ThrowDomainErrorIfNotSatisfied(this);
        var inviterId = userId;
        Emit(new ChannelCreatorCreatedEvent(requestInfo,
            channelId,
            userId,
            inviterId,
            date,
            isBroadcast));
    }

    public void EditBanned(RequestInfo requestInfo,
        long adminId,
        long channelId,
        long memberUserId,
        ChatBannedRights bannedRights)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);

        bool kicked;
        long kickedBy;
        bool left = _state.Left;
        bool removedFromKicked = false;
        bool removedFromBanned = false;
        // Only an active member affects the participant count when kicked
        var wasActiveMember = !_state.Left && !_state.Kicked;
        // User is banned all rights
        if (bannedRights.ViewMessages)
        {
            kicked = true;
            kickedBy = adminId;
            left = true;
        }
        else
        {
            kicked = false;
            kickedBy = 0;
        }

        if (_state.BannedRights != null)
        {
            if (_state.BannedRights.ViewMessages && !bannedRights.ViewMessages)
            {
                removedFromKicked = true;
            }
            else if (bannedRights.ToIntValue() == ChatBannedRights.CreateDefaultBannedRights().ToIntValue())
            {
                removedFromBanned = true;
            }
        }

        var banned = bannedRights.ToIntValue() != ChatBannedRights.CreateDefaultBannedRights().ToIntValue();
        Emit(new ChannelMemberBannedRightsChangedEvent(requestInfo,
            adminId,
            channelId,
            memberUserId,
            _state.IsBot,
            kicked,
            kickedBy,
            left,
            banned,
            removedFromKicked,
            removedFromBanned,
            bannedRights,
            _state.IsAdmin,
            wasActiveMember
            ));
    }

    public void LeaveChannel(RequestInfo requestInfo,
        long channelId,
        long memberUserId,
        bool notifyOtherParticipants
        )
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        if (_state.Left || _state.Kicked)
        {
            RpcErrors.RpcErrors400.UserNotParticipant.ThrowRpcError();
        }

        Emit(new ChannelMemberLeftEvent(requestInfo, channelId, memberUserId, _state.IsBot, _state.Broadcast, notifyOtherParticipants));
    }

    public void LeaveChannel2(RequestInfo requestInfo,
        long channelId,
        long memberUserId)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new ChannelMemberLeftEvent2(requestInfo, channelId, memberUserId, _state.IsBot, _state.Broadcast));
    }

    protected override Task<ChannelMemberSnapshot> CreateSnapshotAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(new ChannelMemberSnapshot(_state.Banned, _state.BannedRights, _state.Kicked,
            _state.KickedBy, _state.Left, _state.IsBot, _state.Broadcast, _state.UntilDate, _state.IsAdmin));
    }

    protected override Task LoadSnapshotAsync(ChannelMemberSnapshot snapshot, ISnapshotMetadata metadata, CancellationToken cancellationToken)
    {
        _state.LoadSnapshot(snapshot);
        return Task.CompletedTask;
    }
}
