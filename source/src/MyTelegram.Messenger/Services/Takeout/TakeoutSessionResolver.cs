using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Takeout;

/// <summary>
/// Resolves the active takeout session for a request — supporting both the in-process
/// <see cref="TakeoutContext"/> (from <c>InvokeWithTakeoutHandler</c>) and native
/// <c>IRequestInput.TakeoutId</c> propagated when <c>session-server</c> unwraps
/// <c>invokeWithTakeout</c> directly.
/// </summary>
public interface ITakeoutSessionResolver
{
    Task<TakeoutSessionScope?> ResolveAsync(IRequestInput input);
}

public sealed class TakeoutSessionResolver(
    IMongoDatabase mongoDatabase,
    ICacheManager<TakeoutCacheItem>? takeoutCacheManager = null)
    : ITakeoutSessionResolver, ITransientDependency
{
    public async Task<TakeoutSessionScope?> ResolveAsync(IRequestInput input)
    {
        if (TakeoutContext.CurrentSession is { } current)
        {
            return current;
        }

        if (input.TakeoutId <= 0)
        {
            return null;
        }

        if (takeoutCacheManager != null)
        {
            var cached = await takeoutCacheManager.GetAsync(TakeoutCacheItem.GetCacheKey(input.UserId));
            if (cached != null && cached.TakeoutId == input.TakeoutId && cached.UserId == input.UserId)
            {
                return new TakeoutSessionScope(
                    TakeoutId: cached.TakeoutId,
                    Contacts: cached.Contacts,
                    MessageUsers: cached.MessageUsers,
                    MessageChats: cached.MessageChats,
                    MessageMegagroups: cached.MessageMegagroups,
                    MessageChannels: cached.MessageChannels,
                    Files: cached.Files,
                    FileMaxSize: cached.FileMaxSize ?? 0L);
            }
        }

        var scope = await LoadFromMongoAsync(mongoDatabase, input.UserId, input.TakeoutId);
        if (scope == null)
        {
            RpcErrors.RpcErrors400.TakeoutInvalid.ThrowRpcError();
        }

        return scope;
    }

    internal static async Task<TakeoutSessionScope?> LoadFromMongoAsync(
        IMongoDatabase mongoDatabase,
        long userId,
        long takeoutId)
    {
        var session = await mongoDatabase.GetCollection<BsonDocument>("takeout_sessions")
            .Find(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("_id", takeoutId),
                Builders<BsonDocument>.Filter.Eq("UserId", userId),
                Builders<BsonDocument>.Filter.Eq("Active", true),
                Builders<BsonDocument>.Filter.Gt("ExpiresAt", DateTime.UtcNow)))
            .FirstOrDefaultAsync();
        if (session == null)
        {
            return null;
        }

        return new TakeoutSessionScope(
            TakeoutId: takeoutId,
            Contacts: ReadBool(session, "Contacts"),
            MessageUsers: ReadBool(session, "MessageUsers"),
            MessageChats: ReadBool(session, "MessageChats"),
            MessageMegagroups: ReadBool(session, "MessageMegagroups"),
            MessageChannels: ReadBool(session, "MessageChannels"),
            Files: ReadBool(session, "Files"),
            FileMaxSize: ReadInt64(session, "FileMaxSize"));
    }

    private static bool ReadBool(BsonDocument doc, string field) =>
        doc.TryGetValue(field, out var val) && val.IsBoolean && val.AsBoolean;

    private static long ReadInt64(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var val) || val.IsBsonNull)
        {
            return 0L;
        }

        return val.BsonType switch
        {
            BsonType.Int64 => val.AsInt64,
            BsonType.Int32 => val.AsInt32,
            BsonType.Double => (long)val.AsDouble,
            _ => 0L
        };
    }
}
