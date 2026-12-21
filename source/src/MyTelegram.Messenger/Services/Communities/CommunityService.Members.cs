using MyTelegram.Schema.Communities;

namespace MyTelegram.Messenger.Services.Communities;

internal sealed partial class CommunityService
{
    private async Task<long> ParticipantAsync(IRequestInput input, IInputPeer participant)
    {
        var peer = await ResolveAsync(input, participant);
        if (peer.PeerType == PeerType.Channel)
        {
            var channel = await queries.ProcessAsync(new GetChannelByIdQuery(peer.PeerId));
            if (channel == null || channel.IsDeleted) RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return channel!.CreatorId;
        }
        var user = await queries.ProcessAsync(new GetUserByIdQuery(peer.PeerId));
        if (user == null || user.IsDeleted == true) RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        return peer.PeerId;
    }

    public async Task<IParticipantJoinedChats> ParticipantChatsAsync(IRequestInput input, RequestGetParticipantJoinedChats obj)
    {
        var row = await LoadAsync(input, obj.Community);
        row.RequireCreator(input.UserId);
        var user = await ParticipantAsync(input, obj.Participant);
        var owned = await OwnersAsync(row.Links);
        var joined = await JoinedAsync(user, row.Links);
        var channels = row.Links.Where(l => !l.Bot && (owned.Contains((l.PeerId, user)) || joined.Contains(l.PeerId))).ToList();
        var (chats, users) = await objects.ResolveAsync(input, [.. channels.Select(l => l.ToPeer())]);
        return new TParticipantJoinedChats
        {
            CreatorChatIds = [.. channels.Where(l => owned.Contains((l.PeerId, user))).Select(l => l.PeerId)],
            JoinedChatIds = [.. channels.Where(l => !owned.Contains((l.PeerId, user))).Select(l => l.PeerId)],
            Chats = chats, Users = users
        };
    }

    public async Task<IBool> BanAsync(IRequestInput input, RequestToggleParticipantBanned obj)
    {
        var row = await LoadAsync(input, obj.Community);
        row.RequireCreator(input.UserId);
        var user = await ParticipantAsync(input, obj.Participant);
        if (user == row.CreatorId) RpcErrors.RpcErrors400.UserAdminInvalid.ThrowRpcError();
        var ban = row.Bans.Find(b => b.UserId == user);
        if (ban == null)
        {
            if (obj.Unban) RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
            var owned = await OwnersAsync(row.Links);
            var removed = row.Links.Where(l => owned.Contains((l.PeerId, user))).ToList();
            row.Links.RemoveAll(l => owned.Contains((l.PeerId, user)));
            row.Requests.RemoveAll(l => l.Owner == user);
            var joined = await JoinedAsync(user, row.Links);
            ban = new(user, input.UserId, [.. joined], Now);
            row.Bans.Add(ban);
            // Persist the join restriction first. A retry can finish a partial fan-out.
            await store.SaveAsync(row);
            foreach (var link in removed)
                await AnnounceAsync(input, link, null);
        }
        var members = await queries.ProcessAsync(new GetChannelMemberListByChannelIdListQuery(user, ban.Channels));
        foreach (var m in members)
        {
            if (obj.Unban ? !m.Kicked || m.KickedBy != ban.AdminId || m.BannedRights != 1 : m.Kicked || m.Left)
                continue;
            var request = input.ToRequestInfo() with { IsSubRequest = true, RequestId = Guid.NewGuid() };
            await commands.PublishAsync(new EditBannedCommand(ChannelMemberId.Create(m.ChannelId, user),
                request, input.UserId, m.ChannelId, user, ChatBannedRights.FromValue(obj.Unban ? 0 : 1, 0)));
        }
        if (obj.Unban)
        {
            row.Bans.Remove(ban);
            await store.SaveAsync(row);
        }
        await InvalidateAsync(user, row.CommunityId);
        return new TBoolTrue();
    }
}
