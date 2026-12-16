using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Bots;

internal sealed record BotForumSettings(bool View, bool Manage, bool Sidebar)
{
    internal static readonly BotForumSettings Disabled = new(false, false, false);
    private static readonly FilterDefinitionBuilder<BsonDocument> F = Builders<BsonDocument>.Filter;
    private static readonly ProjectionDefinition<BsonDocument> Fields = Builders<BsonDocument>.Projection
        .Include("BotUserId").Include("ForumView").Include("ForumCanManageTopics").Include("ForumSidebar")
        .Include("Guard").Include("Guestchat").Include("InlineGeo").Include("InlineEnabled").Include("CanManageBots").Exclude("_id");
    private static IMongoCollection<BsonDocument> Collection(IMongoDatabase db) => db.GetCollection<BsonDocument>("botfather-bot-state");

    internal static BotForumSettings Read(BsonDocument? row) => row == null ? Disabled : new(
        row.GetValue("ForumView", false).ToBoolean(), row.GetValue("ForumCanManageTopics", true).ToBoolean(),
        row.GetValue("ForumSidebar", false).ToBoolean());

    internal static async Task<BotForumSettings> GetAsync(IMongoDatabase db, long botId) =>
        Read(await Collection(db).Find(F.Eq("BotUserId", botId)).Project(Fields).FirstOrDefaultAsync());

    internal static async Task SetAsync(IMongoDatabase db, long owner, long botId, bool? view, bool? manage, bool? sidebar,
        bool? guest = null, bool? communication = null, bool? geo = null, bool? manager = null, bool? guard = null)
    {
        var filter = F.Eq("BotUserId", botId) & F.Eq("OwnerId", owner);
        var changes = new BsonDocument();
        if (view.HasValue) changes["ForumView"] = view.Value;
        if (manage.HasValue) changes["ForumCanManageTopics"] = manage.Value;
        if (sidebar.HasValue) changes["ForumSidebar"] = sidebar.Value;
        if (guard.HasValue) changes["Guard"] = guard.Value;
        if (guest.HasValue) changes["Guestchat"] = guest.Value;
        if (communication.HasValue) changes["BotToBot"] = communication.Value;
        if (geo.HasValue) changes["InlineGeo"] = geo.Value;
        if (manager.HasValue) changes["CanManageBots"] = manager.Value;
        var owned = changes.ElementCount == 0 ? await Collection(db).Find(filter).AnyAsync() :
            (await Collection(db).UpdateOneAsync(filter, new BsonDocument("$set", changes))).MatchedCount == 1;
        if (!owned) RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
    }

    // Legacy BotFather users are read models without an aggregate. Load their owner-managed settings
    // from BotFather's own collection in one projection, including on synchronous conversion paths.
    internal static async Task ApplyAsync(IMongoDatabase db, IReadOnlyCollection<TUser> users)
    {
        var bots = users.Where(u => u.Bot).ToArray();
        if (bots.Length == 0) return;
        Apply(bots, await Collection(db).Find(F.In("BotUserId", bots.Select(u => u.Id))).Project(Fields).ToListAsync());
    }

    internal static void Apply(IMongoDatabase db, IReadOnlyCollection<TUser> users)
    {
        var bots = users.Where(u => u.Bot).ToArray();
        if (bots.Length > 0) Apply(bots, Collection(db).Find(F.In("BotUserId", bots.Select(u => u.Id))).Project(Fields).ToList());
    }

    private static void Apply(TUser[] bots, List<BsonDocument> rows)
    {
        var byId = rows.ToDictionary(row => row["BotUserId"].ToInt64());
        foreach (var bot in bots)
        {
            var row = byId.GetValueOrDefault(bot.Id);
            var settings = Read(row);
            bot.BotGuard = row?.GetValue("Guard", false).ToBoolean() == true;
            bot.BotGuestchat = row?.GetValue("Guestchat", false).ToBoolean() == true;
            bot.BotInlineGeo = row?.GetValue("InlineEnabled", false).ToBoolean() == true && row.GetValue("InlineGeo", false).ToBoolean();
            if (row != null && row.TryGetValue("CanManageBots", out var manager)) bot.BotCanManageBots = manager.ToBoolean();
            bot.BotForumView = settings.View;
            bot.BotForumCanManageTopics = settings.View && settings.Manage;
            bot.BotForumSidebar = settings.View && settings.Sidebar;
        }
    }
}
