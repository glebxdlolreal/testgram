using MongoDB.Driver;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Schema.Communities;

namespace MyTelegram.Messenger.Services.Communities;

internal sealed partial class CommunityService(CommunityStore store, IAccessHashHelper2 hashes, IPeerHelper peers,
    IFromMessagePeerResolver contexts, IBotOwnershipChecker bots, IQueryProcessor queries, IIdGenerator ids,
    IChatlistPeerObjectsResolver objects, IAppConfigHelper config, IObjectMessageSender sender, ICommandBus commands,
    IMessageAppService messages)
    : ITransientDependency
{
    private static int Now => DateTime.UtcNow.ToTimestamp();

    private async Task<Peer> ResolveAsync(IRequestInput input, IInputPeer target)
    {
        switch (target)
        {
            case TInputPeerChat chat:
                // Basic groups here already use the megagroup model (messages.migrateChat).
                var group = await queries.ProcessAsync(new GetChannelByIdQuery(chat.ChatId));
                if (group is not { Broadcast: false, IsDeleted: false, IsMonoforum: false } || group.CreatorId != input.UserId)
                    RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
                return new Peer(PeerType.Channel, chat.ChatId);
            case TInputPeerChannelFromMessage c:
                await contexts.ResolveChannelIdAsync(input, c.Peer, c.MsgId, c.ChannelId);
                break;
            case TInputPeerUserFromMessage u:
                await contexts.ResolveUserIdAsync(input, u.Peer, u.MsgId, u.UserId);
                break;
            case TInputPeerChannel or TInputPeerUser:
                await hashes.CheckAccessHashAsync(input, target);
                break;
            default:
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                break;
        }
        return peers.GetPeer(target, input.UserId)!;
    }

    private async Task<CommunityLink> OwnedAsync(IRequestInput input, Peer peer, bool visible)
    {
        var bot = peer.PeerType == PeerType.User;
        if (bot)
        {
            var user = await queries.ProcessAsync(new GetUserByIdQuery(peer.PeerId));
            if (user is not { Bot: true } || user.IsDeleted == true || !await bots.IsOwnerAsync(peer.PeerId, input.UserId))
                RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        }
        else
        {
            var channel = await queries.ProcessAsync(new GetChannelByIdQuery(peer.PeerId));
            if (channel is not { IsDeleted: false, IsMonoforum: false })
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            if (channel!.CreatorId != input.UserId) RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();
        }
        return new(peer.PeerId, bot, input.UserId, visible, Now);
    }

    private void Add(Community row, CommunityLink link)
    {
        var max = config.GetInt32Value(link.Bot ? "community_bot_peers_limit" : "community_peers_limit", 0);
        if (row.Links.Count(l => l.Bot == link.Bot) >= max)
            new RpcError(400, "COMMUNITY_PEERS_TOO_MUCH").ThrowRpcError();
        row.Links.Add(link);
    }

    private async Task<Community> LoadAsync(IRequestInput input, IInputChannel target)
    {
        if (target is TInputChannel channel &&
            (await FindAsync(input, [channel])).TryGetValue(channel.ChannelId, out var row))
            return row;
        RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        return null!;
    }

    public async Task<Dictionary<long, Community>> FindAsync(IRequestInput input, List<TInputChannel> channels)
    {
        if (channels.Count == 0) return [];
        var filter = Builders<Community>.Filter.In(x => x.CommunityId, channels.Select(c => c.ChannelId));
        var rows = (await (await store.GetAsync()).Find(filter).ToListAsync()).ToDictionary(r => r.CommunityId);
        foreach (var c in channels.Where(c => rows.ContainsKey(c.ChannelId)))
        {
            await hashes.CheckAccessHashAsync(input, c.ChannelId, c.AccessHash, AccessHashType.Community);
            if (rows[c.ChannelId].IsBanned(input.UserId)) new RpcError(400, "CHANNEL_PRIVATE").ThrowRpcError();
        }
        return rows;
    }

    private TCommunity Chat(Community row, IRequestInput input, bool joined) => new()
    {
        Id = row.CommunityId, Creator = row.CreatorId == input.UserId, Left = !joined,
        AccessHash = hashes.GenerateAccessHash(input.UserId, input.AccessHashKeyId, row.CommunityId, AccessHashType.Community),
        Title = row.Title, Date = (int)row.Date, Photo = new TChatPhotoEmpty(),
        CollapsedInDialogs = row.Collapsed.Contains(input.UserId)
    };

    private async Task<HashSet<long>> JoinedAsync(long user, IEnumerable<CommunityLink> links)
    {
        var channelIds = links.Where(l => !l.Bot).Select(l => l.PeerId).Distinct().ToList();
        if (channelIds.Count == 0) return [];
        var members = await queries.ProcessAsync(new GetChannelMemberListByChannelIdListQuery(user, channelIds));
        return members.Where(m => !m.Kicked && !m.Left).Select(m => m.ChannelId).ToHashSet();
    }

    private async Task<TUpdates> NotifyAsync(IRequestInput input, Community row, CommunityLink? createdLink = null)
    {
        var updates = new TUpdates
        {
            Date = Now, Seq = 0, Chats = [Chat(row, input, true)], Users = [],
            Updates = [new TUpdateChannel { ChannelId = row.CommunityId }]
        };
        // A client that already has the founding chat needs its new link immediately,
        // before the next getDialogs refresh. Keep just one updateChannel for TDLib.
        if (createdLink != null)
        {
            var (chats, users) = await objects.ResolveAsync(input, [createdLink.ToPeer()]);
            foreach (var c in chats.OfType<TChannel>()) c.LinkedCommunityId = row.CommunityId;
            foreach (var b in users.OfType<TUser>()) b.LinkedCommunityId = row.CommunityId;
            updates.Chats.AddRange(chats);
            updates.Users.AddRange(users);
        }
        await sender.PushMessageToPeerAsync(input.UserId.ToUserPeer(), updates, input.PermAuthKeyId);
        return updates;
    }

    public async Task<IUpdates> CreateAsync(IRequestInput input, Schema.Communities.RequestCreate obj)
    {
        if (string.IsNullOrWhiteSpace(obj.Title) || obj.Title.Length > 128)
            RpcErrors.RpcErrors400.ChatTitleEmpty.ThrowRpcError();
        if (obj.About?.Length > 255) new RpcError(400, "ABOUT_TOO_LONG").ThrowRpcError();
        var link = await OwnedAsync(input, await ResolveAsync(input, obj.Peer), !obj.Hidden);
        // TDLib's UpdatesManager ignores regular channel IDs when extracting a new community.
        var id = 1_000_000_000_000L + await ids.NextLongIdAsync(IdType.ChannelId);
        var row = new Community { Id = id, CommunityId = id, CreatorId = input.UserId,
            Title = obj.Title, About = obj.About ?? "", Date = Now };
        Add(row, link);
        await store.SaveAsync(row, true);
        await AnnounceAsync(input, link, row.CommunityId);
        return await NotifyAsync(input, row, link);
    }

    private async Task AnnounceAsync(IRequestInput input, CommunityLink link, long? communityId)
    {
        // Each peer has its own message sequence and fan-out. The link RPC already
        // returns its own answer; the service message must reach the caller too.
        var request = input.ToRequestInfo() with { ReqMsgId = 0, RequestId = Guid.NewGuid(), IsSubRequest = true };
        var message = new SendMessageInput(request, input.UserId, link.ToPeer(), string.Empty,
            Random.Shared.NextInt64(), sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text, messageAction: new TMessageActionChangeCommunity { CommunityId = communityId });
        await messages.SendMessageAsync([message]);
    }

    public async Task<IChats> GetJoinedAsync(IRequestInput input)
    {
        var f = Builders<Community>.Filter;
        var memberships = await queries.ProcessAsync(new GetAllJoinedChannelIdListQuery(input.UserId));
        var rows = await (await store.GetAsync()).Find(f.In("Links.PeerId", memberships) | f.Eq(r => r.CreatorId, input.UserId))
            .SortByDescending(r => r.CommunityId).ToListAsync();
        return new TChats { Chats = [.. (await ChatsAsync(input, rows.Where(r => !r.IsBanned(input.UserId)).ToList()))
            .Where(c => !c.Left)] };
    }

    public async Task<List<TCommunity>> ChatsAsync(IRequestInput input, IReadOnlyCollection<Community> rows)
    {
        var joined = await JoinedAsync(input.UserId, rows.SelectMany(r => r.Links));
        return rows.Select(r => Chat(r, input, r.CreatorId == input.UserId ||
            r.Links.Any(l => joined.Contains(l.PeerId)))).ToList();
    }

    public async Task<IUpdates> CollapseAsync(IRequestInput input, RequestToggleCommunityCollapsedInDialogs obj)
    {
        var row = await LoadAsync(input, obj.Community);
        if ((await ChatsAsync(input, [row]))[0].Left) new RpcError(400, "USER_NOT_PARTICIPANT").ThrowRpcError();
        row.Collapsed.Remove(input.UserId);
        if (obj.Collapsed) row.Collapsed.Add(input.UserId);
        await store.SaveAsync(row);
        return await NotifyAsync(input, row);
    }
}
