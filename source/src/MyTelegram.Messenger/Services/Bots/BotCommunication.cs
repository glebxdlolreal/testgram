using MongoDB.Bson;
using MongoDB.Driver;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Services.Bots;

public sealed class BotCommunication(IMongoDatabase database, IConnectionMultiplexer redis) : ITransientDependency
{
    internal static bool IsBot(long id) => id is >= MyTelegramConsts.BotUserInitId and < MyTelegramConsts.ChatIdInitId;

    internal static bool Allows(BsonDocument? settings, long user) =>
        settings == null || !settings.GetValue("AccessRestricted", false).ToBoolean() ||
        settings.GetValue("OwnerId", 0).ToInt64() == user ||
        settings.GetValue("AccessUsers", new BsonArray()).AsBsonArray.Any(id => id.ToInt64() == user);

    private static readonly ProjectionDefinition<BsonDocument> AccessFields = Builders<BsonDocument>.Projection
        .Include("BotUserId").Include("OwnerId").Include("AccessRestricted").Include("AccessUsers").Exclude("_id");

    internal static async Task CheckAccessAsync(IMongoDatabase db, long bot, long user)
    {
        if (!IsBot(bot) || MyTelegramConsts.IsReservedSystemBotUserId(bot)) return;
        var settings = await db.GetCollection<BsonDocument>("botfather-bot-state")
            .Find(new BsonDocument { ["BotUserId"] = bot, ["AccessRestricted"] = true }).Project(AccessFields).FirstOrDefaultAsync();
        if (!Allows(settings, user)) RpcErrors.RpcErrors403.ChatWriteForbidden.ThrowRpcError();
    }

    internal Task CheckAccessAsync(long bot, long user) => CheckAccessAsync(database, bot, user);

    internal Task<List<BsonDocument>> RestrictionsAsync(IEnumerable<long> bots) => RestrictionsAsync(database, bots);

    internal static Task<List<BsonDocument>> RestrictionsAsync(IMongoDatabase db, IEnumerable<long> bots) =>
        db.GetCollection<BsonDocument>("botfather-bot-state")
            .Find(Builders<BsonDocument>.Filter.In("BotUserId", bots) & Builders<BsonDocument>.Filter.Eq("AccessRestricted", true))
            .Project(AccessFields).ToListAsync();

    internal async Task<HashSet<long>> EnabledAsync(IEnumerable<long> ids)
    {
        var filter = Builders<BsonDocument>.Filter;
        var rows = await database.GetCollection<BsonDocument>("botfather-bot-state")
            .Find(filter.In("BotUserId", ids.Distinct()) & filter.Eq("BotToBot", true))
            .Project(Builders<BsonDocument>.Projection.Include("BotUserId")).ToListAsync();
        return rows.Select(row => row["BotUserId"].ToInt64()).ToHashSet();
    }

    internal async Task CheckPrivateAsync(long sender, long target, bool business)
    {
        var allowed = await EnabledAsync([sender, target]);
        if (sender == target || !allowed.Contains(sender) || !business && !allowed.Contains(target))
            new RpcError(400, "USER_BOT_TO_BOT_DISABLED").ThrowRpcError();
    }

    internal async Task LimitAsync(long sender, long peer)
    {
        var key = $"bots:conversation:{Math.Min(sender, peer)}:{Math.Max(sender, peer)}";
        var count = (long)await redis.GetDatabase().ScriptEvaluateAsync("""
            local count = redis.call('INCR', KEYS[1])
            if count == 1 then redis.call('EXPIRE', KEYS[1], 30) end
            return count
            """, [key]);
        if (count > 40) RpcErrors.RpcErrors420.FloodWaitX.ThrowRpcError(30);
    }

    internal static bool Receives(bool senderEnabled, bool recipientEnabled, bool admin, bool privacy,
        bool reply, string message, string? username)
    {
        if (recipientEnabled && (admin || !privacy)) return true;
        if (!senderEnabled && !recipientEnabled) return false;
        if (reply) return true;
        if (string.IsNullOrEmpty(username)) return false;
        foreach (var word in message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = word.IndexOf('@');
            if (word[0] == '/' && separator is > 1 and <= 33 && word[(separator + 1)..].Equals(username, StringComparison.OrdinalIgnoreCase) &&
                word[1..separator].All(character => char.IsAsciiLetterOrDigit(character) || character == '_')) return true;
        }
        return false;
    }
}
