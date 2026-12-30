namespace MyTelegram.Domain.Aggregates.UserName;

[EnableAutoGeneration]
public class UserNameAggregate : SnapshotAggregateRoot<UserNameAggregate, UserNameId, UserNameSnapshot>
{
    private readonly UserNameState _state = new();
    public UserNameAggregate(UserNameId id) : base(id, SnapshotEveryFewVersionsStrategy.Default)
    {
        Register(_state);
    }

    public void CreateUserName(Peer peer, string userName, int date, bool exclusive = false)
    {
        if (IsActive)
        {
            if (!exclusive && _state.Peer == peer)
            {
                // Already registered for this peer (e.g. migration or seeder ran twice)
                return;
            }

            RpcErrors.RpcErrors400.UsernameOccupied.ThrowRpcError();
        }

        Emit(new UserNameCreatedEvent(peer, userName, date));
    }

    /// <summary>
    /// Releases the username. When <paramref name="ownerPeer"/> is supplied, only releases if
    /// it is still registered for that peer so stale releases do not drop a name claimed by another peer.
    /// </summary>
    public void DeleteUserName(Peer? ownerPeer = null)
    {
        if (!IsActive)
        {
            return;
        }

        if (ownerPeer != null && !IsOwnedBy(ownerPeer))
        {
            return;
        }

        var peer = _state.Peer ?? ownerPeer;
        Emit(new UserNameDeletedEvent(peer));
    }

    [DoNotInheritRequestCommand]
    public void UpdateUserName(RequestInfo requestInfo,
        Peer peer,
        string? userName,
        string? oldUserName
        )
    {
        var date = DateTime.UtcNow.ToTimestamp();
        if (string.IsNullOrEmpty(userName))
        {
            // Removing the username: this aggregate is the one of the old username, it must belong to the peer
            if (!IsActive || !IsOwnedBy(peer))
            {
                RpcErrors.RpcErrors400.UsernameNotModified.ThrowRpcError();
            }

            Emit(new UserNameChangedEvent(requestInfo, peer, userName, oldUserName, date));
            return;
        }

        // Reserved service bots are allowed shorter names than users are: Telegram's own are @gif,
        // @vid, @pic, and only the data seeder can create a peer inside the reserved block, so the
        // ordinary five-character floor still applies to everything a user can register.
        var minLength = MyTelegramConsts.IsReservedSystemBotUserId(peer.PeerId)
            ? 1
            : MyTelegramConsts.UsernameMinLength;

        if (userName.Length > MyTelegramConsts.UsernameMaxLength || userName.Length < minLength)
        {
            RpcErrors.RpcErrors400.UsernameInvalid.ThrowRpcError();
        }

        if (IsActive)
        {
            RpcErrors.RpcErrors400.UsernameOccupied.ThrowRpcError();
        }

        Emit(new UserNameChangedEvent(requestInfo, peer, userName, oldUserName, date));
    }

    private bool IsActive => !IsNew && !_state.IsDeleted;

    // Legacy snapshots did not store the peer; treat them as owned by the caller.
    private bool IsOwnedBy(Peer peer) => _state.Peer == null || _state.Peer == peer;

    protected override Task<UserNameSnapshot> CreateSnapshotAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(new UserNameSnapshot(_state.UserName, _state.IsDeleted, _state.Peer));
    }
    protected override Task LoadSnapshotAsync(UserNameSnapshot snapshot,
        ISnapshotMetadata metadata,
        CancellationToken cancellationToken)
    {
        _state.LoadSnapshot(snapshot);
        return Task.CompletedTask;
    }
}
