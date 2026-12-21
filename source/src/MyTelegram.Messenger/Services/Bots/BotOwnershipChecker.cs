using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>
/// Answers whether a user owns a bot. Methods that let a user act on behalf of a bot -
/// <c>bots.setBotInfo</c>, <c>bots.setCustomVerification</c> - are otherwise wide open: being a bot
/// is not the same as being <em>your</em> bot.
/// </summary>
public interface IBotOwnershipChecker
{
    /// <summary>
    /// A bot is owned by the user recorded in <c>bot-owners</c>, or by the <c>CreatorUserId</c> on
    /// the bot's user read model - both are written depending on how the bot was registered.
    /// </summary>
    Task<List<(long Bot, long Owner)>> GetOwnersAsync(List<long> ids);
    Task<bool> IsOwnerAsync(long botUserId, long userId);
}

/// <inheritdoc />
public class BotOwnershipChecker(IMongoDatabase mongoDatabase) : IBotOwnershipChecker, ITransientDependency
{
    public async Task<List<(long Bot, long Owner)>> GetOwnersAsync(List<long> ids)
    {
        var f = Builders<BsonDocument>.Filter;
        var owners = await mongoDatabase.GetCollection<BsonDocument>("bot-owners").Find(f.In("BotId", ids))
            .Project(Builders<BsonDocument>.Projection.Include("BotId").Include("OwnerId")).ToListAsync();
        var users = await mongoDatabase.GetCollection<BsonDocument>("eventflow-userreadmodel")
            .Find(f.In("UserId", ids) & f.Eq("Bot", true) & f.Ne("IsDeleted", true))
            .Project(Builders<BsonDocument>.Projection.Include("UserId").Include("CreatorUserId")).ToListAsync();
        var active = users.Select(u => u["UserId"].ToInt64()).ToHashSet();
        return [.. owners.Where(o => active.Contains(o["BotId"].ToInt64())).Select(o => (o["BotId"].ToInt64(), o["OwnerId"].ToInt64())),
            .. users.Where(u => u.GetValue("CreatorUserId", BsonNull.Value).IsNumeric)
                .Select(u => (u["UserId"].ToInt64(), u["CreatorUserId"].ToInt64()))];
    }

    public async Task<bool> IsOwnerAsync(long botUserId, long userId)
    {
        var ownedViaBotOwners = await mongoDatabase.GetCollection<BsonDocument>("bot-owners")
            .Find(Builders<BsonDocument>.Filter.Eq("BotId", botUserId) &
                  Builders<BsonDocument>.Filter.Eq("OwnerId", userId))
            .Limit(1)
            .AnyAsync();
        if (ownedViaBotOwners)
        {
            return true;
        }

        return await mongoDatabase.GetCollection<BsonDocument>("eventflow-userreadmodel")
            .Find(Builders<BsonDocument>.Filter.Eq("UserId", botUserId) &
                  Builders<BsonDocument>.Filter.Eq("CreatorUserId", userId))
            .Limit(1)
            .AnyAsync();
    }
}
