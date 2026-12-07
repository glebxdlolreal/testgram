using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Caching;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>
/// Replace the contents of an entire <a href="https://corefork.telegram.org/api/block">blocklist, see here for more info »</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.setBlocked"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SetBlockedHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IBlockCacheAppService blockCacheAppService,
    IPeerSettingsService peerSettingsService,
    IObjectMessageSender objectMessageSender)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestSetBlocked, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Contacts.RequestSetBlocked obj)
    {
        if (obj.Limit < 0)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var validatedPeers = new List<Peer>();
        var inputPeers = obj.Id ?? [];
        var channelFromMessageIds = new HashSet<long>();

        foreach (var inputPeer in inputPeers)
        {
            if (inputPeer is null or TInputPeerEmpty)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            await accessHashHelper2.CheckAccessHashAsync(input, inputPeer);
            var peer = peerHelper.GetPeer(inputPeer, input.UserId);
            if (peer == null || peer.PeerId <= 0 || peer.PeerType == PeerType.Chat)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            if (peer!.PeerType == PeerType.Self ||
                (peer.PeerType == PeerType.User &&
                 (peer.PeerId == input.UserId || PeerKindHelper.IsSystemUserId(peer.PeerId))))
            {
                RpcErrors.RpcErrors400.ContactIdInvalid.ThrowRpcError();
            }

            if (peer.PeerType is not (PeerType.User or PeerType.Channel))
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            if (inputPeer is TInputPeerChannelFromMessage)
            {
                channelFromMessageIds.Add(peer.PeerId);
            }

            validatedPeers.Add(peer);
        }

        var newPeers = validatedPeers
            .DistinctBy(p => (p.PeerType, p.PeerId))
            .ToList();

        if (obj.Limit > 0 && newPeers.Count > obj.Limit)
        {
            newPeers = newPeers.Take(obj.Limit).ToList();
        }

        var oldPage = await blockCacheAppService.GetBlockedAsync(input.UserId, 0, int.MaxValue, obj.MyStoriesFrom);
        var oldPeers = oldPage.Items.Select(p => new Peer(p.TargetPeerType, p.TargetPeerId)).ToHashSet();

        // Batch-validate existence (and non-deleted status for newly added peers).
        var targetUserIds = newPeers
            .Where(p => p.PeerType == PeerType.User)
            .Select(p => p.PeerId)
            .ToList();
        if (targetUserIds.Count > 0)
        {
            var userMap = (await userAppService.GetListAsync(targetUserIds))
                .ToDictionary(u => u.UserId);
            foreach (var targetUserId in targetUserIds)
            {
                if (!userMap.TryGetValue(targetUserId, out var user))
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                if (user!.IsDeleted == true && !oldPeers.Contains(new Peer(PeerType.User, targetUserId)))
                {
                    RpcErrors.RpcErrors400.InputUserDeactivated.ThrowRpcError();
                }
            }
        }

        var targetChannelIds = newPeers
            .Where(p => p.PeerType == PeerType.Channel)
            .Select(p => p.PeerId)
            .ToList();
        if (targetChannelIds.Count > 0)
        {
            var channelMap = (await channelAppService.GetListAsync(targetChannelIds))
                .ToDictionary(c => c.ChannelId);
            foreach (var targetChannelId in targetChannelIds)
            {
                if (!channelMap.TryGetValue(targetChannelId, out var channel))
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                var isExisting = oldPeers.Contains(new Peer(PeerType.Channel, targetChannelId));
                if (channel!.IsDeleted && !isExisting)
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                if (!isExisting &&
                    string.IsNullOrEmpty(channel.UserName) &&
                    !channelFromMessageIds.Contains(targetChannelId) &&
                    !await channelAppService.IsChannelMemberAsync(input.UserId, targetChannelId))
                {
                    RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
                }
            }
        }

        var newPeerSet = newPeers.ToHashSet();
        await blockCacheAppService.ReplaceBlockedAsync(input.UserId, newPeers, obj.MyStoriesFrom);

        var changedPeers = newPeers
            .Where(p => !oldPeers.Contains(p))
            .Concat(oldPeers.Where(p => !newPeerSet.Contains(p)))
            .Distinct()
            .ToList();

        if (changedPeers.Count > 0)
        {
            var blockStates = await blockCacheAppService.GetPeerBlockStatesAsync(input.UserId, changedPeers)
                              ?? new Dictionary<Peer, (bool Blocked, bool BlockedMyStoriesFrom)>();
            var updates = new List<IUpdate>(changedPeers.Count);
            foreach (var peer in changedPeers)
            {
                blockStates.TryGetValue(peer, out var state);
                updates.Add(ToUpdate(peer, state.Blocked, state.BlockedMyStoriesFrom));
            }

            await objectMessageSender.PushMessageToPeerAsync(
                new Peer(PeerType.User, input.UserId),
                new TUpdates
                {
                    Updates = [.. updates],
                    Users = [],
                    Chats = [],
                    Date = CurrentDate,
                    Seq = 0,
                });

            if (!obj.MyStoriesFrom)
            {
                foreach (var peer in changedPeers)
                {
                    await peerSettingsService.PushUpdateAsync(input.UserId, peer, excludeAuthKeyId: 0, layer: input.Layer);
                }
            }
        }

        return new TBoolTrue();
    }

    private static TUpdatePeerBlocked ToUpdate(Peer peer, bool blocked, bool blockedMyStoriesFrom) =>
        new()
        {
            Blocked = blocked,
            BlockedMyStoriesFrom = blockedMyStoriesFrom,
            PeerId = peer.PeerType switch
            {
                PeerType.Channel => new TPeerChannel { ChannelId = peer.PeerId },
                PeerType.Chat => new TPeerChat { ChatId = peer.PeerId },
                _ => new TPeerUser { UserId = peer.PeerId },
            },
        };
}
