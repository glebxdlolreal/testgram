namespace MyTelegram.Messenger.Services.Communities;

internal sealed partial class CommunityService
{
    public async Task<List<long>> SearchChannelsAsync(IRequestInput input, IInputChannel community)
    {
        var row = await LoadAsync(input, community);
        return [.. await JoinedAsync(input.UserId, row.VisibleTo(input.UserId))];
    }

    public async Task<List<Community>> DecorateAsync(IRequestInput input, IEnumerable<IChat> chats, IEnumerable<IUser> users)
    {
        var channels = chats.OfType<TChannel>().ToList();
        var bots = users.OfType<TUser>().Where(u => u.Bot).ToList();
        var rows = await store.LinkedAsync(channels.Select(c => c.Id).Concat(bots.Select(b => b.Id)));
        rows.RemoveAll(r => r.IsBanned(input.UserId));
        var links = rows
            .SelectMany(r => r.VisibleTo(input.UserId).Select(l => (l.PeerId, r.CommunityId)))
            .ToDictionary(t => t.PeerId, t => t.CommunityId);
        foreach (var channel in channels)
            if (links.TryGetValue(channel.Id, out var id)) channel.LinkedCommunityId = id;
        foreach (var bot in bots)
            if (links.TryGetValue(bot.Id, out var id)) bot.LinkedCommunityId = id;
        return rows;
    }

    public async Task AddDialogsAsync(IRequestInput input, TVector<IDialog> dialogs, TVector<IChat> chats, TVector<IUser> users)
    {
        // Use the same link snapshot for both sides of the response. Passing an array's
        // Contains to Mongo LINQ on .NET 10 can bind to the unsupported span overload.
        var rows = await DecorateAsync(input, chats, users);
        var linked = chats.OfType<TChannel>().Select(c => c.LinkedCommunityId)
            .Concat(users.OfType<TUser>().Select(u => u.LinkedCommunityId)).OfType<long>().ToHashSet();
        rows.RemoveAll(r => !linked.Contains(r.CommunityId));
        if (rows.Count == 0) return;
        foreach (var community in await ChatsAsync(input, rows))
        {
            if (community.Left) continue;
            chats.Add(community);
            if (community.CollapsedInDialogs)
                dialogs.Add(new TDialogCommunity { CommunityId = community.Id, NotifySettings = new TPeerNotifySettings() });
        }
    }

    public async Task<Schema.Messages.IChatFull?> FullAsync(IRequestInput input, IInputChannel target)
    {
        var row = await TryCommunityAsync(input, target);
        if (row == null) return null;
        var admin = row.CreatorId == input.UserId;
        var links = row.VisibleTo(input.UserId).ToList();
        var joined = await JoinedAsync(input.UserId, row.Links);
        var (chats, users) = await objects.ResolveAsync(input, [.. links.Select(l => l.ToPeer())]);
        foreach (var c in chats.OfType<TChannel>()) c.LinkedCommunityId = row.CommunityId;
        foreach (var b in users.OfType<TUser>()) b.LinkedCommunityId = row.CommunityId;
        chats.Add(Chat(row, input, admin || joined.Count > 0));
        return new Schema.Messages.TChatFull
        {
            Chats = chats, Users = users,
            FullChat = new TCommunityFull
            {
                Id = row.CommunityId, About = row.About, ChatPhoto = new TPhotoEmpty(),
                AdminsCount = admin ? 1 : null, KickedCount = admin ? row.Bans.Count : null,
                PeerLinkRequestsPending = admin ? row.Requests.Count : null,
                LinkedPeers = [.. links.Select(l => new TCommunityPeer
                {
                    Peer = l.ToPeer().ToPeer(), Visible = l.Visible, CanViewHistory = joined.Contains(l.PeerId)
                })]
            }
        };
    }
}
