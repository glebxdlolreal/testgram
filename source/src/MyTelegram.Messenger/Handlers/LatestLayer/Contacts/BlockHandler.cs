using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Caching;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>
/// Adds a peer to a blocklist, see <a href="https://corefork.telegram.org/api/block">here »</a> for more info.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 CONTACT_ID_INVALID The provided contact ID is invalid.
/// 400 INPUT_USER_DEACTIVATED The specified user was deleted.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.block"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class BlockHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IBlockCacheAppService blockCacheAppService,
    IPeerSettingsService peerSettingsService,
    IObjectMessageSender objectMessageSender)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestBlock, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestBlock obj)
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

        if (target.PeerType == PeerType.User)
        {
            var user = await userAppService.GetAsync((long?)target.PeerId);
            if (user == null)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            if (user!.IsDeleted == true)
            {
                RpcErrors.RpcErrors400.InputUserDeactivated.ThrowRpcError();
            }
        }
        else if (target.PeerType == PeerType.Channel)
        {
            var channel = await channelAppService.GetAsync((long?)target.PeerId);
            if (channel == null || channel.IsDeleted)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            if (string.IsNullOrEmpty(channel!.UserName) &&
                obj.Id is not TInputPeerChannelFromMessage &&
                !await channelAppService.IsChannelMemberAsync(input.UserId, channel.ChannelId))
            {
                RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
            }
        }
        else
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await blockCacheAppService.BlockAsync(input.UserId, target.PeerId, target.PeerType, obj.MyStoriesFrom);

        // updatePeerBlocked reports the combined current state of BOTH blocklists so clients
        // never overwrite the other flag (e.g. story-blocking a peer must not set blocked=true).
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

        // Per https://corefork.telegram.org/api/block, emit updatePeerBlocked to ALL currently
        // logged-in sessions of the caller (and never to the blocked peer).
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
