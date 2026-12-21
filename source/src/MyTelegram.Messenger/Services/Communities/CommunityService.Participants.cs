using MyTelegram.Schema.Channels;

namespace MyTelegram.Messenger.Services.Communities;

internal sealed partial class CommunityService
{
    private async Task<Community?> TryCommunityAsync(IRequestInput input, IInputChannel target)
    {
        if (target is not TInputChannel channel) return null;
        return (await FindAsync(input, [channel])).GetValueOrDefault(channel.ChannelId);
    }

    private static Schema.IChannelParticipant ToParticipant(Community row, long user, long date)
    {
        if (user == row.CreatorId)
            return new TChannelParticipantCreator
            {
                UserId = user,
                AdminRights = new TChatAdminRights { ChangeInfo = true, BanUsers = true, ManageLinkedPeers = true, AddAdmins = true }
            };
        if (row.Bans.Find(b => b.UserId == user) is { } ban)
            return new TChannelParticipantBanned
            {
                Peer = new TPeerUser { UserId = user }, Left = true, KickedBy = ban.AdminId,
                Date = (int)ban.Date, BannedRights = new TChatBannedRights { ViewMessages = true }
            };
        return new Schema.TChannelParticipant { UserId = user, Date = (int)Math.Max(date, row.Date) };
    }

    public async Task<Schema.Channels.IChannelParticipant?> ParticipantAsync(IRequestInput input, RequestGetParticipant request)
    {
        var row = await TryCommunityAsync(input, request.Channel);
        if (row == null) return null;
        var user = request.Participant is TInputPeerSelf ? input.UserId : await ParticipantAsync(input, request.Participant);
        if (user != input.UserId && user != row.CreatorId) row.RequireCreator(input.UserId);
        var date = row.Date;
        if (user != row.CreatorId && !row.IsBanned(user))
        {
            var ids = row.Links.Where(l => !l.Bot).Select(l => l.PeerId).ToList();
            var members = await queries.ProcessAsync(new GetChannelMemberListByChannelIdListQuery(user, ids));
            var active = members.Where(m => !m.Left && !m.Kicked).Min(m => (int?)m.Date);
            if (!active.HasValue) RpcErrors.RpcErrors400.UserNotParticipant.ThrowRpcError();
            date = active.GetValueOrDefault();
        }
        var (chats, users) = await objects.ResolveAsync(input, [user.ToUserPeer(), row.CreatorId.ToUserPeer()]);
        return new Schema.Channels.TChannelParticipant { Participant = ToParticipant(row, user, date), Chats = chats, Users = users };
    }

    public async Task<IChannelParticipants?> ParticipantsAsync(IRequestInput input, RequestGetParticipants request)
    {
        var row = await TryCommunityAsync(input, request.Channel);
        if (row == null) return null;
        // Ownership of one linked group does not grant access to the other groups' rosters.
        if (request.Filter is not TChannelParticipantsAdmins) row.RequireCreator(input.UserId);
        var limit = request.Limit is > 0 and <= 200 ? request.Limit : 200;
        var offset = Math.Max(request.Offset, 0);
        var query = request.Filter switch
        {
            TChannelParticipantsKicked kicked => kicked.Q,
            TChannelParticipantsBanned banned => banned.Q,
            TChannelParticipantsSearch search => search.Q,
            TChannelParticipantsContacts contacts => contacts.Q,
            TChannelParticipantsMentions mentions => mentions.Q,
            _ => null
        };

        var entries = new List<(long Id, long Date)>();
        if (request.Filter is TChannelParticipantsKicked or TChannelParticipantsBanned)
        {
            // Communities have full bans only; both client filters refer to the same ban list.
            entries.AddRange(row.Bans.AsEnumerable().Reverse().Select(b => (b.UserId, b.Date)));
        }
        else
        {
            entries.Add((row.CreatorId, row.Date));
            if (request.Filter is not TChannelParticipantsAdmins)
                entries.AddRange(await store.ActiveParticipantsAsync(row));
        }
        if (request.Filter is TChannelParticipantsBots)
            entries.RemoveAll(p => !Bots.BotCommunication.IsBot(p.Id));
        if (request.Filter is TChannelParticipantsContacts)
        {
            var contacts = (await queries.ProcessAsync(new GetContactUserIdListQuery(input.UserId))).ToHashSet();
            entries.RemoveAll(p => !contacts.Contains(p.Id));
        }
        if (!string.IsNullOrWhiteSpace(query))
        {
            var matching = await store.SearchUsersAsync(entries.Select(p => p.Id), query.Trim());
            entries.RemoveAll(p => !matching.Contains(p.Id));
        }

        var page = entries.Skip(offset).Take(limit).ToList();
        if (request.Hash != 0 && request.Hash == VectorHashHelper.ComputeHash(page.Select(p => p.Id)))
            return new TChannelParticipantsNotModified();
        var peers = page.Select(p => p.Id.ToUserPeer()).ToList();
        if (page.Count > 0 && request.Filter is TChannelParticipantsKicked or TChannelParticipantsBanned)
            peers.Add(row.CreatorId.ToUserPeer());
        var (chats, users) = await objects.ResolveAsync(input, peers);
        return new TChannelParticipants
        {
            Count = entries.Count, Chats = chats, Users = users,
            Participants = [.. page.Select(p => ToParticipant(row, p.Id, p.Date))]
        };
    }
}
