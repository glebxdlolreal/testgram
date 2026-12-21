using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Schema.Bots;

namespace MyTelegram.Messenger.Services.Bots;

public sealed class ManagedBotAccess(IMongoDatabase database, IQueryProcessor queries,
    IAccessHashHelper2 hashes, IUserConverterService users) : ITransientDependency
{
    private readonly IMongoCollection<BsonDocument> _bots = database.GetCollection<BsonDocument>("botfather-bot-state");

    private async Task<(BsonDocument Filter, BsonDocument Settings)> ResolveAsync(IRequestInput input, IInputUser bot)
    {
        var caller = await queries.ProcessAsync(new GetUserByIdQuery(input.UserId));
        if (caller is not { Bot: true } || caller.IsDeleted == true)
            RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();

        if (bot is not TInputUser) RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        var target = (TInputUser)bot;
        await hashes.CheckAccessHashAsync(input, target);
        var filter = new BsonDocument { ["ManagerBotId"] = input.UserId, ["BotUserId"] = target.UserId };
        var settings = await _bots.Find(filter).Project(Builders<BsonDocument>.Projection
            .Include("OwnerId").Include("AccessRestricted").Include("AccessUsers")).FirstOrDefaultAsync();
        var user = await queries.ProcessAsync(new GetUserByIdQuery(target.UserId));
        if (settings == null || user is not { Bot: true } || user.IsDeleted == true)
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        return (filter, settings!);
    }

    public async Task<IAccessSettings> GetAsync(IRequestInput input, IInputUser bot)
    {
        var (_, settings) = await ResolveAsync(input, bot);
        var restricted = settings.GetValue("AccessRestricted", false).ToBoolean();
        var ids = settings.GetValue("AccessUsers", new BsonArray()).AsBsonArray.Select(x => x.ToInt64()).ToList();
        return new TAccessSettings
        {
            Restricted = restricted,
            AddUsers = restricted && ids.Count > 0 ? new TVector<IUser>(await users.GetUserListAsync(input, ids)) : null
        };
    }

    public async Task EditAsync(IRequestInput input, RequestEditAccessSettings request)
    {
        var (filter, settings) = await ResolveAsync(input, request.Bot);
        var update = Builders<BsonDocument>.Update.Set("AccessRestricted", request.Restricted).Unset("AccessRequest");
        if (!request.Restricted)
            update = update.Unset("AccessUsers");
        else if (request.AddUsers != null)
        {
            var owner = settings["OwnerId"].ToInt64();
            var ids = new HashSet<long>();
            foreach (var item in request.AddUsers)
            {
                if (item is not TInputUser) RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
                var user = (TInputUser)item;
                await hashes.CheckAccessHashAsync(input, user);
                if (user.UserId != owner) ids.Add(user.UserId);
                if (ids.Count > 10) RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
            }
            if (ids.Count > 0)
            {
                var found = await queries.ProcessAsync(new GetUsersByUserIdListQuery(ids.ToList()));
                if (!ids.SetEquals(found.Where(u => u.IsDeleted != true).Select(u => u.UserId)))
                    RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
            }
            filter["OwnerId"] = owner;
            update = update.Set("AccessUsers", new BsonArray(ids));
        }
        if ((await _bots.UpdateOneAsync(filter, update)).MatchedCount == 0)
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
    }
}
