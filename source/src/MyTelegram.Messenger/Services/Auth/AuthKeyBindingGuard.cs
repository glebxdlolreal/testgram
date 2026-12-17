using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Auth;

/// <summary>Prevents an active permanent MTProto key already bound to an account from being rebound during login.</summary>
public interface IAuthKeyBindingGuard
{
    Task EnsureCanBindAsync(long permAuthKeyId, long targetUserId, CancellationToken cancellationToken = default);
}

public sealed class AuthKeyBindingGuard(IMongoDatabase database) : IAuthKeyBindingGuard, ISingletonDependency
{
    public async Task EnsureCanBindAsync(long permAuthKeyId, long targetUserId, CancellationToken cancellationToken = default)
    {
        if (permAuthKeyId == 0) return;

        var authKeys = database.GetCollection<BsonDocument>("eventflow-authkeyreadmodel");
        var currentBinding = await authKeys.Find(Builders<BsonDocument>.Filter.Eq("AuthKeyId", permAuthKeyId))
            .Project(Builders<BsonDocument>.Projection.Include("_id").Include("UserId").Include("IsActive"))
            .FirstOrDefaultAsync(cancellationToken);

        if (currentBinding == null)
        {
            return;
        }

        if (!TryGetUserId(currentBinding, out var currentUserId))
        {
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
        }

        // A revoked key no longer grants access to its previous account. Allow the
        // caller to complete a fresh phone-code login with it; the code (and 2FA, if
        // enabled) still proves control of the destination account. Active keys remain
        // pinned to their current owner to prevent cross-account rebinding.
        if (currentBinding.TryGetValue("IsActive", out var isActive) &&
            isActive.BsonType == BsonType.Boolean && !isActive.AsBoolean)
        {
            return;
        }

        if (currentUserId > 0 && currentUserId != targetUserId)
        {
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
        }

        // The latest binding is authoritative for the legitimate account to which a
        // permanent key can return. Historical bindings are retained for audit, but must
        // not permanently lock that account out after a key has been revoked.
    }

    private static bool TryGetUserId(BsonDocument document, out long userId)
    {
        userId = 0;
        if (!document.TryGetValue("UserId", out var value) || value.IsBsonNull)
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
