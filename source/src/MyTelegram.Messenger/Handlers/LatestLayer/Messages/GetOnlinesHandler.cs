namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Get count of online users in a chat.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getOnlines"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetOnlinesHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IChannelAppService channelAppService,
    IQueryProcessor queryProcessor,
    IUserStatusCacheAppService userStatusCacheAppService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetOnlines, MyTelegram.Schema.IChatOnlines>
{
    protected override async Task<MyTelegram.Schema.IChatOnlines> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetOnlines obj)
    {
        if (obj.Peer is null or TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await accessHashHelper2.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerId <= 0 || peer.PeerType is not (PeerType.Channel or PeerType.Chat))
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var channelReadModel = await channelAppService.GetAsync((long?)peer!.PeerId);
        if (channelReadModel == null || channelReadModel.IsDeleted)
        {
            if (peer.PeerType == PeerType.Chat)
            {
                RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
            }
            else
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }
        }

        if (await channelAppService.SendRpcErrorIfNoReadAccessAsync(input, channelReadModel!))
        {
            return null!;
        }

        // Broadcast channels do not expose per-member online counts.
        if (channelReadModel!.Broadcast)
        {
            return new TChatOnlines { Onlines = 0 };
        }

        var memberIds = await queryProcessor.ProcessAsync(new GetChannelMemberListQuery(peer.PeerId));
        var onlineCount = 0;
        foreach (var memberId in memberIds)
        {
            if (userStatusCacheAppService.GetUserStatus(memberId) is TUserStatusOnline)
            {
                onlineCount++;
            }
        }

        return new TChatOnlines
        {
            Onlines = onlineCount
        };
    }
}
