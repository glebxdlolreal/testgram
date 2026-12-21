using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Communities;

internal sealed record CommunityLink(long PeerId, bool Bot, long Owner, bool Visible, long Date)
{
    public Peer ToPeer() => new(Bot ? PeerType.User : PeerType.Channel, PeerId);
}

internal sealed record CommunityBan(long UserId, long AdminId, List<long> Channels, long Date = 0);

[BsonIgnoreExtraElements]
internal sealed class Community
{
    public long Id { get; init; }
    public long CommunityId { get; init; }
    public long CreatorId { get; init; }
    public string Title { get; init; } = "";
    public string About { get; init; } = "";
    public long Date { get; init; }
    public long Version { get; set; }
    public List<CommunityLink> Links { get; init; } = [];
    public List<CommunityLink> Requests { get; init; } = [];
    public List<CommunityBan> Bans { get; init; } = [];
    public List<long> Collapsed { get; init; } = [];
    public IEnumerable<CommunityLink> VisibleTo(long user) => Links.Where(l => l.Visible || CreatorId == user);
    public bool IsBanned(long user) => Bans.Any(b => b.UserId == user);
    public void RequireCreator(long user)
    {
        if (user != CreatorId) RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();
    }
}

internal sealed class CommunityStore(IMongoDatabase database) : ICommunityLinkResolver, ISingletonDependency
{
    private readonly IMongoCollection<Community> rows = database.GetCollection<Community>("communities");
    private readonly SemaphoreSlim gate = new(1);
    private volatile bool initialized;

    public async Task<IMongoCollection<Community>> GetAsync()
    {
        if (initialized) return rows;
        await gate.WaitAsync();
        try
        {
            if (initialized) return rows;
            // Original single-link documents used the founding channel as _id.
            var legacy = database.GetCollection<BsonDocument>("communities");
            var old = Builders<BsonDocument>.Filter.Exists("Links", false);
            await legacy.UpdateManyAsync(old, Builders<BsonDocument>.Update.Pipeline(
                new BsonDocument[] { new("$set", new BsonDocument
                {
                    ["Version"] = 0L, ["Links"] = new BsonArray { new BsonDocument
                    {
                        ["PeerId"] = "$_id", ["Owner"] = "$CreatorId", ["Bot"] = false,
                        ["Date"] = "$Date", ["Visible"] = new BsonDocument("$not", new BsonArray { "$Hidden" })
                    }}
                }) }));
            var keys = Builders<Community>.IndexKeys;
            await rows.Indexes.CreateManyAsync([
                new(keys.Ascending(x => x.CommunityId), new CreateIndexOptions { Unique = true }),
                new(keys.Ascending("Links.PeerId"), new CreateIndexOptions<Community>
                {
                    Unique = true, PartialFilterExpression = Builders<Community>.Filter.Exists("Links.PeerId")
                })
            ]);
            initialized = true;
            return rows;
        }
        finally { gate.Release(); }
    }

    public async Task SaveAsync(Community row, bool create = false)
    {
        var collection = await GetAsync();
        try
        {
            if (create) await collection.InsertOneAsync(row);
            else
            {
                var version = row.Version++;
                var result = await collection.ReplaceOneAsync(r => r.Id == row.Id && r.Version == version, row);
                if (result.MatchedCount == 0) RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
            }
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        }
    }

    public async Task<List<Community>> DecorateAsync(long userId, IEnumerable<IChat> chats, IEnumerable<IUser> users)
    {
        var channels = chats.OfType<TChannel>().ToList();
        var bots = users.OfType<TUser>().Where(u => u.Bot).ToList();
        var rows = await LinkedAsync(channels.Select(c => c.Id).Concat(bots.Select(b => b.Id)));
        rows.RemoveAll(r => r.IsBanned(userId));
        var links = rows
            .SelectMany(r => r.VisibleTo(userId).Select(l => (l.PeerId, r.CommunityId)))
            .ToDictionary(t => t.PeerId, t => t.CommunityId);
        foreach (var channel in channels)
            channel.LinkedCommunityId = links.TryGetValue(channel.Id, out var id) ? id : null;
        foreach (var bot in bots)
            bot.LinkedCommunityId = links.TryGetValue(bot.Id, out var id) ? id : null;
        return rows;
    }

    public async Task ApplyAsync(long userId, IObject result)
    {
        await CommunityMessagePeers.AddAsync(database, result);
        // Dialogs and full profiles already use one snapshot for the peers and the
        // community objects. Don't race that snapshot with a second read.
        if (result is Schema.Messages.IDialogs or Schema.Messages.IPeerDialogs or Schema.Messages.IChatFull)
            return;
        if (result is not IAccessHashOwner owner) return;

        // Generated peer traversal includes chats and users nested in messages,
        // participant pages, search results, channel differences and updates.
        var peers = owner.GetAccessHashes().Where(p => p is TChannel or TUser { Bot: true }).ToList();
        if (peers.Count != 0)
            await DecorateAsync(userId, peers.OfType<IChat>(), peers.OfType<IUser>());
    }

    public async Task<List<Community>> LinkedAsync(IEnumerable<long> ids)
    {
        var peers = ids.Distinct().ToArray();
        if (peers.Length == 0) return [];
        return await (await GetAsync()).Find(Builders<Community>.Filter.In("Links.PeerId", peers)).ToListAsync();
    }

    public async Task<List<(long Id, long Date)>> ActiveParticipantsAsync(Community row)
    {
        var channels = row.Links.Where(l => !l.Bot).Select(l => l.PeerId).ToList();
        if (channels.Count == 0) return [];
        var f = Builders<BsonDocument>.Filter;
        var members = await database.GetCollection<BsonDocument>("eventflow-channelmemberreadmodel")
            .Aggregate()
            .Match(f.In("ChannelId", channels) & f.Ne("Left", true) & f.Ne("Kicked", true) &
                   f.Nin("UserId", row.Bans.Select(b => b.UserId).Append(row.CreatorId)))
            .Group<BsonDocument>(new BsonDocument { ["_id"] = "$UserId", ["Date"] = new BsonDocument("$min", "$Date") })
            .Sort(Builders<BsonDocument>.Sort.Descending("Date").Ascending("_id")).ToListAsync();
        return members.Select(m => (m["_id"].ToInt64(), m["Date"].ToInt64())).ToList();
    }

    public async Task<HashSet<long>> SearchUsersAsync(IEnumerable<long> ids, string query)
    {
        var f = Builders<BsonDocument>.Filter;
        var term = new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(query.TrimStart('@')), "i");
        var matches = await database.GetCollection<BsonDocument>("eventflow-userreadmodel")
            .Find(f.In("UserId", ids) & (f.Regex("FirstName", term) | f.Regex("LastName", term) | f.Regex("UserName", term)))
            .Project(Builders<BsonDocument>.Projection.Include("UserId")).ToListAsync();
        return matches.Select(m => m["UserId"].ToInt64()).ToHashSet();
    }

    public async Task CheckJoinAsync(long channelId, long userId)
    {
        if (await (await GetAsync()).Find(Builders<Community>.Filter.Eq("Links.PeerId", channelId) &
            Builders<Community>.Filter.Eq("Bans.UserId", userId)).AnyAsync())
            new RpcError(400, "USER_BANNED_IN_CHANNEL").ThrowRpcError();
    }
}
