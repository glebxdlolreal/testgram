using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Device;

namespace MyTelegram.Messenger.Services.Auth;

/// <summary>Prevents a permanent MTProto key from being rebound to a different account during login.</summary>
public interface IAuthKeyBindingGuard
{
    Task EnsureCanBindAsync(long permAuthKeyId, long targetUserId, CancellationToken cancellationToken = default);
    Task ClaimVerifiedOwnershipAsync(long permAuthKeyId, long targetUserId,
        CancellationToken cancellationToken = default);
}

public sealed class AuthKeyBindingGuard(IMongoDatabase database) : IAuthKeyBindingGuard, ISingletonDependency
{
    private const string OwnerRegistryCollection = "authkey-owner-registry";
    private Task? _ownerRegistryIndexTask;

    public async Task EnsureCanBindAsync(long permAuthKeyId, long targetUserId,
        CancellationToken cancellationToken = default)
    {
        if (permAuthKeyId == 0) return;

        var authKeys = database.GetCollection<BsonDocument>("eventflow-authkeyreadmodel");
        var currentBinding = await authKeys.Find(Builders<BsonDocument>.Filter.Eq("AuthKeyId", permAuthKeyId))
            .Project(Builders<BsonDocument>.Projection.Include("_id").Include("UserId").Include("IsActive"))
            .FirstOrDefaultAsync(cancellationToken);

        var currentUserId = 0L;
        if (currentBinding != null && !TryGetUserId(currentBinding, "UserId", out currentUserId))
        {
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
        }

        var historicalOwners = await GetHistoricalOwnersAsync(permAuthKeyId, cancellationToken);
        if (currentUserId > 0)
        {
            historicalOwners.Add(currentUserId);
            historicalOwners.Sort();
        }

        if (historicalOwners.Count > 1)
        {
            await QuarantineAsync(permAuthKeyId, historicalOwners, cancellationToken);
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
        }

        if (historicalOwners.Count == 1 && historicalOwners[0] != targetUserId)
        {
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
        }

        // Revocation removes access, not ownership. A revoked key remains pinned to its
        // recorded owner and can return only through that owner's normal login flow.
        if (currentBinding != null && currentUserId > 0 && currentUserId != targetUserId)
        {
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
        }

        var registry = database.GetCollection<BsonDocument>(OwnerRegistryCollection);
        var registered = await registry.Find(
                Builders<BsonDocument>.Filter.Eq("PermAuthKeyId", permAuthKeyId))
            .FirstOrDefaultAsync(cancellationToken);
        if (registered != null)
        {
            if (!registered.TryGetValue("State", out var state) || !state.IsString ||
                !string.Equals(state.AsString, "Active", StringComparison.Ordinal))
            {
                RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
            }

            if (!TryGetUserId(registered, "OwnerUserId", out var registeredOwner) ||
                registeredOwner != targetUserId)
            {
                RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
            }
        }

    }

    public async Task ClaimVerifiedOwnershipAsync(long permAuthKeyId, long targetUserId,
        CancellationToken cancellationToken = default)
    {
        await EnsureCanBindAsync(permAuthKeyId, targetUserId, cancellationToken);
        if (permAuthKeyId == 0 || targetUserId <= 0)
        {
            return;
        }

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

    private async Task<List<long>> GetHistoricalOwnersAsync(long permAuthKeyId, CancellationToken cancellationToken)
    {
        var owners = new HashSet<long>();
        var events = database.GetCollection<BsonDocument>("eventflow.events");
        var aggregateId = DeviceId.Create(permAuthKeyId).Value;
        var filter = Builders<BsonDocument>.Filter.Eq("AggregateId", aggregateId);
        var history = await events.Find(filter)
            .Project(Builders<BsonDocument>.Projection.Include("Metadata").Include("Data"))
            .ToListAsync(cancellationToken);

        foreach (var item in history)
        {
            var metadata = item.TryGetValue("Metadata", out var metadataValue) && metadataValue.IsString
                ? metadataValue.AsString
                : string.Empty;
            var isDeviceCreated = metadata.Contains("DeviceCreatedEvent", StringComparison.Ordinal);
            if (!isDeviceCreated &&
                !metadata.Contains("BindUidToDeviceEvent", StringComparison.Ordinal) &&
                !metadata.Contains("BindUserIdToAuthKey", StringComparison.Ordinal))
            {
                continue;
            }

            if (!item.TryGetValue("Data", out var data))
            {
                RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
            }

            if (data.IsBsonDocument)
            {
                if (isDeviceCreated &&
                    (!TryGetUserId(data.AsBsonDocument, "PermAuthKeyId", out var eventKeyId) ||
                     eventKeyId != permAuthKeyId))
                {
                    RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
                }

                if (!TryGetUserId(data.AsBsonDocument, "UserId", out var documentOwner))
                {
                    RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
                }

                AddOwner(owners, documentOwner);
            }
            else if (data.IsString)
            {
                try
                {
                    using var json = System.Text.Json.JsonDocument.Parse(data.AsString);
                    if (isDeviceCreated &&
                        (!json.RootElement.TryGetProperty("PermAuthKeyId", out var eventKey) ||
                         !eventKey.TryGetInt64(out var eventKeyId) || eventKeyId != permAuthKeyId))
                    {
                        RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
                    }

                    var jsonOwner = 0L;
                    if (!json.RootElement.TryGetProperty("UserId", out var userId) ||
                        !userId.TryGetInt64(out jsonOwner))
                    {
                        RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
                    }

                    AddOwner(owners, jsonOwner);
                }
                catch (System.Text.Json.JsonException)
                {
                    RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
                }
            }
            else
            {
                RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
            }
        }

        return owners.Order().ToList();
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
                Builders<BsonDocument>.Filter.Eq("PermAuthKeyId", permAuthKeyId),
                update,
                new UpdateOptions { IsUpsert = true },
                cancellationToken);
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            // Another request already recorded the quarantine; fail closed either way.
        }
    }

    private static void AddOwner(HashSet<long> owners, long owner)
    {
        if (owner > 0)
        {
            owners.Add(owner);
        }
    }

    private static bool TryGetUserId(BsonDocument document, string fieldName, out long userId)
    {
        userId = 0;
        if (!document.TryGetValue(fieldName, out var value) || value.IsBsonNull)
        {
            return true;
        }

        switch (value.BsonType)
        {
            case BsonType.Int64:
                userId = value.AsInt64;
                return true;
            case BsonType.Int32:
                userId = value.AsInt32;
                return true;
            case BsonType.Double:
                userId = (long)value.AsDouble;
                return true;
            default:
                return false;
        }
    }
}
