using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Bots;

internal sealed class GroupBotCommands(IQueryProcessor queries, IUserConverterService users, IMongoDatabase database)
    : ITransientDependency
{
    public async Task ApplyAsync(IRequestInput input, IChannelReadModel channel, IChannelMemberReadModel? member,
        Schema.Messages.IChatFull response)
    {
        if (channel.Broadcast || channel.IsMonoforum || response.FullChat is not TChannelFull full ||
            member is not { Left: false, Kicked: false } || member.UserId != input.UserId || member.ChannelId != channel.ChannelId)
            return;

        var members = await queries.ProcessAsync(new GetBotMembersByChannelIdQuery(channel.ChannelId));
        var ids = members.Select(m => m.UserId).Distinct().Order().ToList();
        if (ids.Count == 0) return;

        var bots = (await users.GetUserListAsync(input, ids)).Where(u => u.Bot && !u.Deleted).ToDictionary(u => u.Id);
        var blocked = await BotCommunication.RestrictionsAsync(database, bots.Keys);
        foreach (var row in blocked)
            if (!BotCommunication.Allows(row, input.UserId)) bots.Remove(row["BotUserId"].ToInt64());
        if (bots.Count == 0) return;
        var device = await queries.ProcessAsync(new GetDeviceByAuthKeyIdQuery(input.PermAuthKeyId));
        var languages = BotCommandScopeHelper.BuildLanguageFallbackChain(device?.LangCode);
        var admin = channel.CreatorId == input.UserId || member.IsAdmin || channel.AdminList.Any(a => a.UserId == input.UserId);
        var lists = await LoadAsync(bots.Keys, channel.ChannelId, input.UserId, admin, languages);
        var included = response.Users.Select(u => u.Id).ToHashSet();
        foreach (var id in ids)
        {
            if (!bots.TryGetValue(id, out var bot)) continue;
            if (included.Add(id)) response.Users.Add(bot);
            full.BotInfo.Add(new TBotInfo { UserId = id, Commands = lists.GetValueOrDefault(id) ?? [] });
        }
    }

    internal Task CheckAccessAsync(long botId, long userId) => BotCommunication.CheckAccessAsync(database, botId, userId);

    internal async Task<Dictionary<long, TVector<IBotCommand>>> LoadAsync(IEnumerable<long> ids, long chat, long user,
        bool admin, List<string> languages)
    {
        // Scope takes priority over language. Never concatenate a fallback list with a more specific one.
        // https://corefork.telegram.org/bots/api#determining-list-of-commands
        var f = Builders<BsonDocument>.Filter;
        var scopes = new Dictionary<string, FilterDefinition<BsonDocument>>();
        void Add(string scope, long? peerId = null, long? userId = null) =>
            scopes.Add(scope, f.Eq("ScopeType", scope) & f.Eq("PeerId", BsonValue.Create(peerId) ?? BsonNull.Value)
                & f.Eq("UserId", BsonValue.Create(userId) ?? BsonNull.Value));
        Add(nameof(TBotCommandScopePeerUser), chat, user);
        if (admin) Add(nameof(TBotCommandScopePeerAdmins), chat);
        Add(nameof(TBotCommandScopePeer), chat);
        if (admin) Add(nameof(TBotCommandScopeChatAdmins));
        Add(nameof(TBotCommandScopeChats));
        Add(nameof(TBotCommandScopeDefault));

        var filter = f.In("BotId", ids) & f.In("LangCode", languages) & f.Or(scopes.Values);
        var rows = await database.GetCollection<BsonDocument>("bot_commands").Find(filter).ToListAsync();
        var result = new Dictionary<long, TVector<IBotCommand>>();
        var order = scopes.Keys.ToList();
        foreach (var group in rows.GroupBy(row => row["BotId"].ToInt64()))
        {
            var first = group.OrderBy(row => order.IndexOf(row["ScopeType"].AsString))
                .ThenBy(row => languages.IndexOf(row["LangCode"].AsString)).First();
            TVector<IBotCommand> commands = [];
            foreach (var command in first["Commands"].AsBsonArray)
                commands.Add(BotCommandScopeHelper.ToCommand(command.AsBsonDocument));
            result[group.Key] = commands;
        }
        return result;
    }
}
