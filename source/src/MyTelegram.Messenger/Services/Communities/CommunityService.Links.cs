using MongoDB.Driver;
using MyTelegram.Schema.Communities;

namespace MyTelegram.Messenger.Services.Communities;

internal sealed partial class CommunityService
{
    public async Task<IBool> LinkAsync(IRequestInput input, RequestTogglePeerLink obj)
    {
        // Android sets visible = !hidden even on unlink. TDLib only sets deleted.
        if (obj.Deleted ? obj.Hidden : obj.Visible == obj.Hidden)
            new RpcError(400, "FLAGS_INVALID").ThrowRpcError();
        var row = await LoadAsync(input, obj.Community);
        var peer = await ResolveAsync(input, obj.Peer);
        var admin = row.CreatorId == input.UserId;
        var existing = row.Links.Find(l => l.PeerId == peer.PeerId);
        var request = row.Requests.Find(l => l.PeerId == peer.PeerId);
        if (obj.Deleted)
        {
            if (!admin) await OwnedAsync(input, peer, false);
            if (existing == null && request == null) RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
            row.Links.RemoveAll(l => l.PeerId == peer.PeerId);
            row.Requests.RemoveAll(l => l.PeerId == peer.PeerId);
        }
        else if (existing != null)
        {
            row.RequireCreator(input.UserId);
            if (existing.Visible == obj.Visible) RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
            row.Links[row.Links.IndexOf(existing)] = existing with { Visible = obj.Visible };
        }
        else
        {
            var link = await OwnedAsync(input, peer, obj.Visible);
            if ((await store.LinkedAsync([peer.PeerId])).Count != 0) RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
            row.Requests.RemoveAll(l => l.PeerId == peer.PeerId);
            if (!admin)
            {
                row.Requests.Add(link);
                await store.SaveAsync(row);
                await InvalidateAsync(row.CreatorId, row.CommunityId);
                new RpcError(400, "COMMUNITY_REQUEST_CREATED").ThrowRpcError();
            }
            Add(row, link);
        }
        await store.SaveAsync(row);
        // Visibility edits and withdrawing a pending request are not link changes.
        if (obj.Deleted && existing != null)
            await AnnounceAsync(input, existing, null);
        else if (!obj.Deleted && existing == null)
            await AnnounceAsync(input, row.Links.Single(l => l.PeerId == peer.PeerId), row.CommunityId);
        await InvalidateAsync(row.CreatorId, row.CommunityId);
        return new TBoolTrue();
    }

    private Task InvalidateAsync(long user, long community) =>
        sender.PushMessageToPeerAsync(user.ToUserPeer(), new TUpdates
        {
            Chats = [], Users = [], Date = Now, Seq = 0, Updates = [new TUpdateChannel { ChannelId = community }]
        });

    public async Task<IPeerLinkRequests> RequestsAsync(IRequestInput input, RequestGetPeerLinkRequests obj)
    {
        var row = await LoadAsync(input, obj.Community);
        var offset = 0;
        if (obj.Offset.Length != 0 && (!int.TryParse(obj.Offset, out offset) || offset < 0))
            new RpcError(400, "OFFSET_INVALID").ThrowRpcError();
        if (obj.Limit <= 0) new RpcError(400, "LIMIT_INVALID").ThrowRpcError();
        var requests = row.Requests.Where(l => row.CreatorId == input.UserId || l.Owner == input.UserId).Reverse().ToList();
        var page = requests.Skip(offset).Take(Math.Min(obj.Limit, 100)).ToList();
        var (chats, users) = await objects.ResolveAsync(input,
            [.. page.SelectMany(l => new[] { l.ToPeer(), l.Owner.ToUserPeer() })]);
        return new TPeerLinkRequests
        {
            TotalCount = requests.Count, Chats = chats, Users = users,
            NextOffset = offset + page.Count < requests.Count ? (offset + page.Count).ToString() : null,
            Requests = [.. page.Select(l => new TCommunityPeerRequest
            {
                Peer = l.ToPeer().ToPeer(), Visible = l.Visible, RequestedBy = l.Owner, Date = (int)l.Date
            })]
        };
    }

    public async Task<IBool> ApproveAsync(IRequestInput input, IInputChannel community, IInputPeer? target, bool reject)
    {
        var row = await LoadAsync(input, community);
        row.RequireCreator(input.UserId);
        var peer = target == null ? null : await ResolveAsync(input, target);
        var selected = row.Requests.Where(l => peer == null || l.PeerId == peer.PeerId).ToList();
        if (selected.Count == 0) RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        if (!reject)
        {
            // Ownership can change between application and approval.
            var owned = await OwnersAsync(selected);
            foreach (var link in selected)
            {
                if (!owned.Contains((link.PeerId, link.Owner)) || row.IsBanned(link.Owner))
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                Add(row, link);
            }
        }
        row.Requests.RemoveAll(l => peer == null || l.PeerId == peer.PeerId);
        await store.SaveAsync(row);
        if (!reject)
            foreach (var link in selected)
                await AnnounceAsync(input, link, row.CommunityId);
        await InvalidateAsync(row.CreatorId, row.CommunityId);
        return new TBoolTrue();
    }

    private async Task<HashSet<(long Peer, long Owner)>> OwnersAsync(List<CommunityLink> links)
    {
        var result = new HashSet<(long, long)>();
        var channels = links.Where(l => !l.Bot).Select(l => l.PeerId).ToList();
        if (channels.Count > 0)
        {
            var rows = await queries.ProcessAsync(new GetChannelByChannelIdListQuery(channels));
            foreach (var c in rows.Where(c => !c.IsDeleted && !c.IsMonoforum)) result.Add((c.ChannelId, c.CreatorId));
        }
        var botIds = links.Where(l => l.Bot).Select(l => l.PeerId).ToList();
        if (botIds.Count > 0) result.UnionWith(await bots.GetOwnersAsync(botIds));
        return result;
    }
}
