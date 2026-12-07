using MyTelegram.Messenger.Services.ActionBar;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;
/// <summary>
/// Obtain a list of sponsored peer search results for a given query.
/// Possible errors
/// Code Type Description
/// 400 SEARCH_QUERY_EMPTY The search query is empty.
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.getSponsoredPeers"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetSponsoredPeersHandler(
    IUserAppService userAppService,
    ISponsoredMessagesService sponsoredMessagesService,
    IChatConverterService chatConverterService,
    IUserConverterService userConverterService)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestGetSponsoredPeers, MyTelegram.Schema.Contacts.ISponsoredPeers>
{
    // Matches TDLib SponsoredMessageManager::get_search_sponsored_dialogs & tdesktop kMinSponsoredQueryLength.
    private const int MinQueryLength = 4;

    protected override async Task<MyTelegram.Schema.Contacts.ISponsoredPeers> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Contacts.RequestGetSponsoredPeers obj)
    {
        var q = NormalizeQuery(obj.Q);
        if (q.Length == 0)
        {
            RpcErrors.RpcErrors400.SearchQueryEmpty.ThrowRpcError();
        }

        if (q.Length < MinQueryLength)
        {
            return new TSponsoredPeersEmpty();
        }

        // Premium users do not receive sponsored peers unless sponsored messages are enabled.
        var selfUser = await userAppService.GetAsync(input.UserId);
        if (selfUser?.Premium == true && !await sponsoredMessagesService.IsSponsoredEnabledForUserAsync(input.UserId))
        {
            return new TSponsoredPeersEmpty();
        }

        var docs = await sponsoredMessagesService.GetActiveSponsoredPeersAsync(q, input.UserId, CurrentDate);
        if (docs.Count == 0)
        {
            return new TSponsoredPeersEmpty();
        }

        var channelIds = docs
            .Where(d => d.PeerType == (int)PeerType.Channel && d.PeerId > 0)
            .Select(d => d.PeerId)
            .Distinct()
            .ToList();
        var userIds = docs
            .Where(d => (d.PeerType == (int)PeerType.User || d.PeerType == (int)PeerType.Self) && d.PeerId > 0)
            .Select(d => d.PeerId)
            .Distinct()
            .ToList();

        var resolvedChats = channelIds.Count > 0
            ? (await chatConverterService.GetChannelListAsync(input, channelIds, layer: input.Layer)) ?? []
            : [];
        var resolvedUsers = userIds.Count > 0
            ? (await userConverterService.GetUserListAsync(input, userIds, layer: input.Layer)) ?? []
            : [];

        // TDLib SponsoredMessageManager.cpp requires every sponsoredPeer.peer to be resolvable from chats/users.
        var chatsById = new Dictionary<long, IChat>();
        foreach (var chat in resolvedChats)
        {
            if (chat is TChannel { Id: > 0 } ch)
            {
                chatsById[ch.Id] = ch;
            }
        }

        var usersById = new Dictionary<long, IUser>();
        foreach (var user in resolvedUsers)
        {
            if (user is TUser { Id: > 0, Deleted: false } u)
            {
                usersById[u.Id] = u;
            }
        }

        var peers = new TVector<ISponsoredPeer>();
        var finalChats = new Dictionary<long, IChat>();
        var finalUsers = new Dictionary<long, IUser>();

        foreach (var doc in docs)
        {
            if (doc.RandomId is not { Length: > 0 })
            {
                continue;
            }

            IPeer? tlPeer = null;
            if (doc.PeerType == (int)PeerType.Channel && chatsById.TryGetValue(doc.PeerId, out var chat))
            {
                tlPeer = new TPeerChannel { ChannelId = doc.PeerId };
                finalChats[doc.PeerId] = chat;
            }
            else if ((doc.PeerType == (int)PeerType.User || doc.PeerType == (int)PeerType.Self) &&
                     usersById.TryGetValue(doc.PeerId, out var user))
            {
                tlPeer = new TPeerUser { UserId = doc.PeerId };
                finalUsers[doc.PeerId] = user;
            }

            if (tlPeer == null)
            {
                continue;
            }

            peers.Add(new TSponsoredPeer
            {
                RandomId = doc.RandomId,
                Peer = tlPeer,
                SponsorInfo = string.IsNullOrEmpty(doc.SponsorInfo) ? null : doc.SponsorInfo,
                AdditionalInfo = string.IsNullOrEmpty(doc.AdditionalInfo) ? null : doc.AdditionalInfo
            });
        }

        if (peers.Count == 0)
        {
            return new TSponsoredPeersEmpty();
        }

        return new TSponsoredPeers
        {
            Peers = peers,
            Chats = new TVector<IChat>(finalChats.Values),
            Users = new TVector<IUser>(finalUsers.Values)
        };
    }

    private static string NormalizeQuery(string? query)
    {
        var q = query?.Trim() ?? string.Empty;
        return q.StartsWith('@') ? q[1..].Trim() : q;
    }
}
