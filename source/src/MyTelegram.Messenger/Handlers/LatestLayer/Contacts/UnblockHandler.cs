using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Caching;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>
/// Deletes a peer from a blocklist, see <a href="https://corefork.telegram.org/api/block">here »</a> for more info.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 CONTACT_ID_INVALID The provided contact ID is invalid.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.unblock"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class UnblockHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IBlockCacheAppService blockCacheAppService,
    IPeerSettingsService peerSettingsService,
    IObjectMessageSender objectMessageSender)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestUnblock, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Contacts.RequestUnblock obj)
    {
        if (obj.Id is null or TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await accessHashHelper2.CheckAccessHashAsync(input, obj.Id);
        var target = peerHelper.GetPeer(obj.Id, input.UserId);
        if (target == null || target.PeerId <= 0)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (target!.PeerType == PeerType.Self ||
            (target.PeerType == PeerType.User &&
             (target.PeerId == input.UserId || PeerKindHelper.IsSystemUserId(target.PeerId))))
        {
            RpcErrors.RpcErrors400.ContactIdInvalid.ThrowRpcError();
        }

        if (target.PeerType == PeerType.Chat)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        // Deleted users/channels MAY be unblocked so callers can clean deleted accounts out of their blocklist.
        if (target.PeerType == PeerType.User)
        {
            var user = await userAppService.GetAsync((long?)target.PeerId);
            if (user == null)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }
        }
        else if (target.PeerType == PeerType.Channel)
        {
            var channel = await channelAppService.GetAsync((long?)target.PeerId);
            if (channel == null)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }
        }
        else
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await blockCacheAppService.UnblockAsync(input.UserId, target.PeerId, target.PeerType, obj.MyStoriesFrom);

        // Emit the true post-unblock state of BOTH blocklists so unblocking from one list
        // preserves the peer's state in the other list across all clients.
        var (isBlocked, isBlockedMyStoriesFrom) = await blockCacheAppService.GetPeerBlockStateAsync(
            input.UserId,
            target.PeerId,
            target.PeerType);

        IPeer targetPeer = target.PeerType switch
        {
            PeerType.Channel => new TPeerChannel { ChannelId = target.PeerId },
            _ => new TPeerUser { UserId = target.PeerId },
        };
        var update = new TUpdatePeerBlocked
        {
            Blocked = isBlocked,
            BlockedMyStoriesFrom = isBlockedMyStoriesFrom,
            PeerId = targetPeer,
        };
        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(update),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = CurrentDate,
            Seq = 0,
        };

        await objectMessageSender.PushMessageToPeerAsync(
            new Peer(PeerType.User, input.UserId),
            updates);

        if (!obj.MyStoriesFrom)
        {
            await peerSettingsService.PushUpdateAsync(input.UserId, target, excludeAuthKeyId: 0, layer: input.Layer);
        }

        return new TBoolTrue();
    }
}
