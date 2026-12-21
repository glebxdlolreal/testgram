namespace MyTelegram.Messenger.Services.Communities;

internal sealed partial class CommunityService
{
    public async Task<List<long>> SearchChannelsAsync(IRequestInput input, IInputChannel community)
    {
        var row = await LoadAsync(input, community);
        return [.. await JoinedAsync(input.UserId, row.VisibleTo(input.UserId))];
    }

    public Task<List<Community>> DecorateAsync(IRequestInput input, IEnumerable<IChat> chats, IEnumerable<IUser> users) =>
        store.DecorateAsync(input.UserId, chats, users);

    public async Task DecorateFullChannelAsync(IRequestInput input, Schema.Messages.IChatFull full)
    {
        if (input.Layer < 228) return;
        var rows = await DecorateAsync(input, full.Chats, full.Users);
        // Android needs the community object as well as its ID to render a cold profile.
        var linked = full.Chats.OfType<TChannel>().Select(c => c.LinkedCommunityId).OfType<long>().ToHashSet();
        rows.RemoveAll(row => !linked.Contains(row.CommunityId));
        if (rows.Count != 0) full.Chats.AddRange(await ChatsAsync(input, rows));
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
