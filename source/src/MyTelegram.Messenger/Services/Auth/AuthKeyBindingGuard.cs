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

        var filter = Builders<BsonDocument>.Filter.Eq("AuthKeyId", permAuthKeyId) &
                     Builders<BsonDocument>.Filter.Gt("UserId", 0L);
        var binding = await database.GetCollection<BsonDocument>("eventflow-authkeyreadmodel")
            .Find(filter).Project(Builders<BsonDocument>.Projection.Include("UserId"))
            .FirstOrDefaultAsync(cancellationToken);

        if (binding != null && binding["UserId"].ToInt64() != targetUserId)
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
    }
}
