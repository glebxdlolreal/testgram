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
            .Project(Builders<BsonDocument>.Projection.Include("_id").Include("UserId"))
            .FirstOrDefaultAsync(cancellationToken);

        if (currentBinding == null)
        {
            return;
        }

        if (!TryGetUserId(currentBinding, out var currentUserId))
        {
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
        }

        if (currentUserId > 0 && currentUserId != targetUserId)
        {
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
        }

        // The read model reflects only the latest binding. A key that was once attached to
        // another account must remain blocked even after it has been revoked or rebound.
        if (!currentBinding.TryGetValue("_id", out var aggregateIdValue) || !aggregateIdValue.IsString)
        {
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
        }

        var aggregateId = aggregateIdValue.AsString;
        var bindingEvents = await database.GetCollection<BsonDocument>("eventflow.events")
            .Find(Builders<BsonDocument>.Filter.Eq("AggregateId", aggregateId) &
                  Builders<BsonDocument>.Filter.Regex("Metadata", new BsonRegularExpression(
                      "\\\"event_name\\\"\\s*:\\s*\\\"BindUserIdToAuthKeyEvent\\\"")))
            .Project(Builders<BsonDocument>.Projection.Include("Data"))
            .ToListAsync(cancellationToken);

        foreach (var bindingEvent in bindingEvents)
        {
            if (!bindingEvent.TryGetValue("Data", out var dataValue) || !dataValue.IsString)
            {
                RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
            }

            try
            {
                using var data = System.Text.Json.JsonDocument.Parse(dataValue.AsString);
                if (data.RootElement.TryGetProperty("UserId", out var userIdValue) &&
                    userIdValue.TryGetInt64(out var historicalUserId) &&
                    historicalUserId > 0 && historicalUserId != targetUserId)
                {
                    RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
                }
            }
            catch (System.Text.Json.JsonException)
            {
                RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
            }
        }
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
