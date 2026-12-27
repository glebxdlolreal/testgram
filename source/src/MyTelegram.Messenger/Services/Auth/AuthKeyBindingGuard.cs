using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Device;

namespace MyTelegram.Messenger.Services.Auth;

/// <summary>Prevents a permanent MTProto key from being rebound to a different account during login.</summary>
public interface IAuthKeyBindingGuard
{
    Task EnsureLoginKeyAsync(long key, CancellationToken ct = default);
    Task<bool> IsQuarantinedAsync(long key, CancellationToken ct = default);
    Task EnsurePhoneLoginAsync(long permAuthKeyId, long targetUserId, CancellationToken cancellationToken = default);
    Task<bool> CanPersonalizeConfigAsync(long key, long user, CancellationToken ct = default);
    Task<bool> IsRevokedAsync(long key);
    Task BeginPasswordLoginAsync(long key, long user, CancellationToken ct = default);
    Task ConsumePasswordLoginAsync(long key, long user);
    Task EnsurePasswordContextAsync(long key, long user, bool requirePending);
    Task EnsureActiveAsync(long key, long user, CancellationToken cancellationToken = default);
    Task EnsureAlternativeLoginAsync(long key, long user, CancellationToken cancellationToken = default);
    Task EnsureCanBindAsync(long permAuthKeyId, long targetUserId, CancellationToken cancellationToken = default);
    Task ClaimVerifiedOwnershipAsync(long permAuthKeyId, long targetUserId,
        CancellationToken cancellationToken = default);
}

public sealed class AuthKeyBindingGuard(IMongoDatabase database, ILogger<AuthKeyBindingGuard>? logger = null)
    : IAuthKeyBindingGuard, ISingletonDependency
{
    private const string OwnerRegistryCollection = "authkey-owner-registry";
    private Task? _ownerRegistryIndexTask;

    private async Task<BsonDocument?> GetBindingAsync(long key, CancellationToken ct) =>
        await database.GetCollection<BsonDocument>("eventflow-authkeyreadmodel")
            .Find(Builders<BsonDocument>.Filter.Eq("AuthKeyId", key))
            .Project(Builders<BsonDocument>.Projection.Include("UserId").Include("IsActive"))
            .SingleOrDefaultAsync(ct);

    public async Task<bool> IsRevokedAsync(long key)
    {
        var current = await GetBindingAsync(key, default);
        return current?.GetValue("IsActive", false) != true;
    }

    private Task<BsonDocument?> GetOwnerAsync(long key, CancellationToken ct) =>
        database.GetCollection<BsonDocument>(OwnerRegistryCollection)
            .Find(Builders<BsonDocument>.Filter.Eq("PermAuthKeyId", key))
            .Project(Builders<BsonDocument>.Projection.Include("State").Include("OwnerUserId"))
            .SingleOrDefaultAsync(ct);

    public async Task<bool> IsQuarantinedAsync(long key, CancellationToken ct = default) =>
        (await GetOwnerAsync(key, ct))?.GetValue("State", "") == "Quarantined";

    public async Task EnsureLoginKeyAsync(long key, CancellationToken ct = default)
    {
        var owner = await GetOwnerAsync(key, ct);
        // A logged-out Android client keeps its permanent key on 401. Signal that a
        // multi-owner key must be replaced before issuing a code or accepting proof.
        if (owner?.GetValue("State", "") == "Quarantined")
            RpcErrors.RpcErrors406.AuthKeyDuplicated.ThrowRpcError();
        if (owner != null && owner.GetValue("State", "") != "Active")
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
    }

    public async Task<bool> CanPersonalizeConfigAsync(long key, long user, CancellationToken ct = default)
    {
        if (key == 0 || user <= 0) return false;
        var binding = await GetBindingAsync(key, ct);
        if (binding == null || binding.GetValue("IsActive", false) != true ||
            !TryGetUserId(binding, "UserId", out var bound) || bound != user)
            return false;
        var owner = await GetOwnerAsync(key, ct);
        return owner != null && owner.GetValue("State", "") == "Active" &&
               TryGetUserId(owner, "OwnerUserId", out var id) && id == user;
    }

    private IMongoCollection<BsonDocument> Pending =>
        database.GetCollection<BsonDocument>("authkey-password-challenges");

    // Called only AFTER first-factor verification. A password proof from a different
    // permanent key, or from before the latest revocation, cannot complete login.
    public async Task BeginPasswordLoginAsync(long key, long user, CancellationToken ct = default)
    {
        await EnsureCanBindAsync(key, user, ct);
        var binding = await GetBindingAsync(key, ct);
        if (binding == null || user <= 0)
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
        var challenge = new BsonDocument
        {
            ["_id"] = key, ["UserId"] = user,
            ["Revocation"] = await LastRevocationAsync(binding!["_id"], ct),
            ["ExpiresAt"] = DateTime.UtcNow.AddMinutes(10)
        };
        await Pending.ReplaceOneAsync(new BsonDocument("_id", key), challenge,
            new ReplaceOptions { IsUpsert = true }, ct);
    }

    private async Task<FilterDefinition<BsonDocument>> PasswordProofAsync(long key, long user,
        BsonDocument? binding = null, CancellationToken ct = default)
    {
        binding ??= await GetBindingAsync(key, ct);
        if (binding == null || key == 0 || user <= 0)
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
        var f = Builders<BsonDocument>.Filter;
        return f.Eq("_id", key) & f.Eq("UserId", user) &
            f.Gt("ExpiresAt", DateTime.UtcNow) &
            f.Eq("Revocation", await LastRevocationAsync(binding!["_id"], ct));
    }

    public async Task EnsurePasswordContextAsync(long key, long user, bool requirePending)
    {
        // The transport can carry a stale user even before the first factor succeeds.
        // Resolve the proof against the SRP destination before touching password attempts.
        if (await Pending.Find(await PasswordProofAsync(key, user)).AnyAsync())
        {
            await EnsureCanBindAsync(key, user);
            return;
        }
        if (requirePending)
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
        await EnsureActiveAsync(key, user);
    }

    public async Task ConsumePasswordLoginAsync(long key, long user)
    {
        var challenge = await Pending.FindOneAndDeleteAsync(await PasswordProofAsync(key, user));
        if (challenge == null)
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
    }

    private async Task<long> LastRevocationAsync(BsonValue id, CancellationToken ct)
    {
        var f = Builders<BsonDocument>.Filter;
        var latest = await database.GetCollection<BsonDocument>("eventflow.events")
            .Find(f.Eq("AggregateId", id) & f.Regex("Metadata", new BsonRegularExpression("AuthKeyUnRegisteredEvent")))
            .SortByDescending(x => x["AggregateSequenceNumber"])
            .Project(Builders<BsonDocument>.Projection.Include("AggregateSequenceNumber"))
            .FirstOrDefaultAsync(ct);
        return latest?["AggregateSequenceNumber"].ToInt64() ?? 0;
    }

    // Recheck both projections at execution time. The session-server's cached user
    // (including a restored session or a sibling PFS connection) is not authority.
    public async Task EnsureActiveAsync(long key, long user, CancellationToken cancellationToken = default)
    {
        if (key == 0 || user <= 0)
            Reject("invalid transport identity");

        for (var attempt = 0; ; attempt++)
        {
            var current = await GetBindingAsync(key, cancellationToken);
            if (current == null)
                Reject("missing permanent key");
            if (current!.GetValue("IsActive", false) != true)
                Reject("inactive permanent key");
            if (!TryGetUserId(current, "UserId", out var bound) || (bound != 0 && bound != user))
                Reject("binding mismatch");

            var registered = await GetOwnerAsync(key, cancellationToken);
            if (registered != null && (registered.GetValue("State", "") != "Active" ||
                !TryGetUserId(registered, "OwnerUserId", out var owner) || owner != user))
                Reject("restricted or mismatched owner");
            if (bound == user && registered != null)
                return;

            // A first-factor challenge is not authorization, nor is it a logout.
            if (await Pending.Find(await PasswordProofAsync(key, user, current, cancellationToken))
                .AnyAsync(cancellationToken))
                RpcErrors.RpcErrors401.SessionPasswordNeeded.ThrowRpcError();
            if (registered == null)
                Reject("missing owner");

            // Sign-in claims the owner before session-server projects the user ID.
            // Never execute on the claim alone or tell Android to discard the session.
            if (attempt == 2)
            {
                logger?.LogWarning("Sign-in pending: active owner but permanent key still unbound");
                new RpcError(500, "RPC_CALL_FAIL").ThrowRpcError();
            }
            await Task.Delay(50, cancellationToken);
        }

        void Reject(string reason)
        {
            logger?.LogWarning("Session authorization rejected: {Reason}", reason);
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
        }
    }

    // Token, bot and passkey logins may use a fresh unbound key, never a revoked one.
    public async Task EnsureAlternativeLoginAsync(long key, long user, CancellationToken cancellationToken = default)
    {
        await EnsureCanBindAsync(key, user, cancellationToken);
        var current = await GetBindingAsync(key, cancellationToken);
        if (current == null || current.GetValue("IsActive", false) != true)
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
    }

    // Logged-out Android retains the old key on 401. Request a fresh key only for
    // a confirmed ownership conflict, never for missing or malformed evidence.
    public Task EnsurePhoneLoginAsync(long permAuthKeyId, long targetUserId,
        CancellationToken cancellationToken = default) =>
        EnsureCanBindAsync(permAuthKeyId, targetUserId, RpcErrors.RpcErrors406.AuthKeyDuplicated, cancellationToken);

    public Task EnsureCanBindAsync(long permAuthKeyId, long targetUserId,
        CancellationToken cancellationToken = default) =>
        EnsureCanBindAsync(permAuthKeyId, targetUserId, RpcErrors.RpcErrors401.AuthKeyUnregistered, cancellationToken);

    private async Task EnsureCanBindAsync(long permAuthKeyId, long targetUserId,
        RpcError ownerConflict, CancellationToken cancellationToken)
    {
        if (permAuthKeyId == 0 || targetUserId < 0)
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();

        var currentBinding = await GetBindingAsync(permAuthKeyId, cancellationToken);
        var currentUserId = 0L;
        if (currentBinding != null && !TryGetUserId(currentBinding, "UserId", out currentUserId))
        {
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
        }

        var registered = await database.GetCollection<BsonDocument>(OwnerRegistryCollection)
            .Find(Builders<BsonDocument>.Filter.Eq("PermAuthKeyId", permAuthKeyId))
            .FirstOrDefaultAsync(cancellationToken);
        var owners = new SortedSet<long>();
        if (registered != null)
        {
            if (registered.GetValue("State", "") != "Active" ||
                !TryGetUserId(registered, "OwnerUserId", out var owner) || owner <= 0)
                RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
            owners.Add(registered["OwnerUserId"].ToInt64());
        }

        if (currentUserId > 0) owners.Add(currentUserId);
        var aggregates = new List<string> { DeviceId.Create(permAuthKeyId).Value };
        if (currentBinding?.GetValue("_id", BsonNull.Value) is BsonString authId)
            aggregates.Add(authId.Value);

        var events = database.GetCollection<BsonDocument>("eventflow.events");
        var history = await events.Find(Builders<BsonDocument>.Filter.In("AggregateId", aggregates) &
                AuthKeyHistory.BindingFilter)
            .Project(AuthKeyHistory.Projection).ToListAsync(cancellationToken);
        foreach (var item in history)
        {
            if (!AuthKeyHistory.TryRead(item, out var key, out var user) || key != permAuthKeyId)
                RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
            if (user > 0) owners.Add(user);
        }

        if (owners.Count > 1)
        {
            await QuarantineAsync(permAuthKeyId, owners, cancellationToken);
            ownerConflict.ThrowRpcError();
        }

        if (owners.Count != 0 && !owners.Contains(targetUserId))
            ownerConflict.ThrowRpcError();
    }

    public async Task ClaimVerifiedOwnershipAsync(long permAuthKeyId, long targetUserId,
        CancellationToken cancellationToken = default)
    {
        await EnsureCanBindAsync(permAuthKeyId, targetUserId, cancellationToken);
        if (targetUserId <= 0)
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();

        await EnsureOwnerRegistryIndexAsync(cancellationToken);
        var registry = database.GetCollection<BsonDocument>(OwnerRegistryCollection);
        try
        {
            await registry.InsertOneAsync(new BsonDocument
            {
                ["PermAuthKeyId"] = permAuthKeyId,
                ["OwnerUserId"] = targetUserId,
                ["FirstClaimedAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["State"] = "Active"
            }, cancellationToken: cancellationToken);
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            // A competing first claim or a prior claim owns the unique key. Only the same
            // active owner may continue; no update can replace the first claimant.
            var winner = await registry.Find(
                    Builders<BsonDocument>.Filter.Eq("PermAuthKeyId", permAuthKeyId))
                .FirstOrDefaultAsync(cancellationToken);
            var winnerOwner = 0L;
            if (winner == null ||
                !winner.TryGetValue("State", out var winnerState) || !winnerState.IsString ||
                !string.Equals(winnerState.AsString, "Active", StringComparison.Ordinal) ||
                !TryGetUserId(winner, "OwnerUserId", out winnerOwner) || winnerOwner != targetUserId)
            {
                RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
            }
        }
    }

    private async Task EnsureOwnerRegistryIndexAsync(CancellationToken cancellationToken)
    {
        var task = Volatile.Read(ref _ownerRegistryIndexTask);
        if (task == null)
        {
            var created = CreateOwnerRegistryIndexAsync();
            task = Interlocked.CompareExchange(ref _ownerRegistryIndexTask, created, null) ?? created;
        }

        try
        {
            await task.WaitAsync(cancellationToken);
        }
        catch
        {
            _ = Interlocked.CompareExchange(ref _ownerRegistryIndexTask, null, task);
            throw;
        }
    }

    private async Task CreateOwnerRegistryIndexAsync()
    {
        var registry = database.GetCollection<BsonDocument>(OwnerRegistryCollection);
        await registry.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("PermAuthKeyId"),
                new CreateIndexOptions { Unique = true, Name = "ux_authkey_owner_key" }),
            cancellationToken: CancellationToken.None);
    }

    private async Task QuarantineAsync(long permAuthKeyId, IReadOnlyCollection<long> owners,
        CancellationToken cancellationToken)
    {
        await EnsureOwnerRegistryIndexAsync(cancellationToken);
        var registry = database.GetCollection<BsonDocument>(OwnerRegistryCollection);
        var update = Builders<BsonDocument>.Update
            .SetOnInsert("PermAuthKeyId", permAuthKeyId)
            .Set("State", "Quarantined")
            .Set("HistoricalOwners", new BsonArray(owners.Select(owner => BsonValue.Create(owner))))
            .Set("QuarantinedAt", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        try
        {
            await registry.UpdateOneAsync(
                Builders<BsonDocument>.Filter.Eq("PermAuthKeyId", permAuthKeyId) &
                Builders<BsonDocument>.Filter.Eq("State", "Active"),
                update,
                new UpdateOptions { IsUpsert = true },
                cancellationToken);
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            // Another request already recorded the quarantine; fail closed either way.
        }
    }

    private static bool TryGetUserId(BsonDocument document, string fieldName, out long userId) =>
        AuthKeyHistory.TryReadLong(document, fieldName, out userId) && userId >= 0;
}
