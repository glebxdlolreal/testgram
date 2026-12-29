namespace MyTelegram.Domain.Aggregates.Messaging;

[JsonConverter(typeof(SystemTextJsonSingleValueObjectConverter<WalletRegistryId>))]
public class WalletRegistryId(string value) : Identity<WalletRegistryId>(value)
{
    public static WalletRegistryId Mainnet => NewDeterministic(GuidFactories.Deterministic.Namespaces.Commands, "wallet_tg_mainnet");
    public static WalletRegistryId Testnet => NewDeterministic(GuidFactories.Deterministic.Namespaces.Commands, "wallet_tg_testnet");
}

// Only public data and an opaque reference to encrypted shares belong in the event stream.
public record WalletBinding(string Address, string Anchor, string PublicKey, long Owner, string? Backup, string Generation);

public class WalletRegistryState : AggregateState<WalletRegistryAggregate, WalletRegistryId, WalletRegistryState>,
    IApply<WalletBindingsChangedEvent>, IApply<WalletMigrationStartedEvent>
{
    public Dictionary<string, WalletBinding> Accounts { get; } = new();
    public Dictionary<long, WalletBinding> ByOwner { get; } = new();
    public HashSet<long>? Pending { get; private set; }

    public void Apply(WalletMigrationStartedEvent e) => Pending = e.UserIds.ToHashSet();

    public void Apply(WalletBindingsChangedEvent e)
    {
        foreach (var wallet in e.Bindings)
            if (Accounts.TryGetValue(wallet.Address, out var old)) ByOwner.Remove(old.Owner);
        foreach (var wallet in e.Bindings)
        {
            if (wallet.Owner > 0) ByOwner.Add(wallet.Owner, wallet);
            Accounts[wallet.Address] = wallet;
            Pending?.Remove(wallet.Owner);
        }
    }
}

public record WalletRegistrySnapshot(List<WalletBinding> Accounts, List<long>? Pending) : ISnapshot;

[EnableAutoGeneration]
public class WalletRegistryAggregate : SnapshotAggregateRoot<WalletRegistryAggregate, WalletRegistryId, WalletRegistrySnapshot>
{
    private readonly WalletRegistryState _state = new();
    public WalletRegistryAggregate(WalletRegistryId id) : base(id, SnapshotEveryFewVersionsStrategy.Default) => Register(_state);
    public IReadOnlyDictionary<string, WalletBinding> Accounts => _state.Accounts;
    public IReadOnlySet<long>? Pending => _state.Pending;
    public WalletBinding? Active(long userId) => _state.ByOwner.GetValueOrDefault(userId);

    protected override Task<WalletRegistrySnapshot> CreateSnapshotAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new WalletRegistrySnapshot(Accounts.Values.ToList(), Pending?.ToList()));

    protected override Task LoadSnapshotAsync(WalletRegistrySnapshot snapshot, ISnapshotMetadata metadata,
        CancellationToken cancellationToken)
    {
        _state.Apply(new WalletBindingsChangedEvent(snapshot.Accounts));
        if (snapshot.Pending != null) _state.Apply(new WalletMigrationStartedEvent(snapshot.Pending));
        return Task.CompletedTask;
    }

    public void StartWalletMigration(List<long> userIds)
    {
        if (Pending == null)
        {
            userIds = userIds.Where(id => id > 0 && Active(id) == null).Distinct().ToList();
            Emit(new WalletMigrationStartedEvent(userIds));
        }
    }

    // One event replaces both owners. Replaying an obsolete command must never displace a newer owner.
    public void ChangeWalletBindings(int expectedVersion, List<WalletBinding> bindings)
    {
        var changed = bindings.Select(x => x.Address).ToHashSet();
        var owners = Accounts.Values.Where(x => !changed.Contains(x.Address) && x.Owner > 0)
            .Select(x => x.Owner).ToHashSet();
        if (Version != expectedVersion || changed.Count != bindings.Count ||
            bindings.Any(x => x.Owner < 0 || (x.Owner > 0 && !owners.Add(x.Owner)) ||
                (Accounts.TryGetValue(x.Address, out var existing) && x.Anchor != existing.Anchor)) ||
            Accounts.Values.Any(x => x.Owner > 0 && !owners.Contains(x.Owner)))
            new RpcError(400, "WALLET_STATE_CHANGED").ThrowRpcError();

        Emit(new WalletBindingsChangedEvent(bindings));
    }
}
