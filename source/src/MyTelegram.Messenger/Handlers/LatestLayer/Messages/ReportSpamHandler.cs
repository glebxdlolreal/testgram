using MyTelegram.Messenger.Services.ActionBar;
using IBool = MyTelegram.Schema.IBool;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Report a new incoming chat for spam, if the <a href="https://corefork.telegram.org/constructor/peerSettings">peer settings</a> of the chat allow us to do that
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.reportSpam"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ReportSpamHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IPeerSettingsStateStore stateStore,
    IPeerSettingsService peerSettingsService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestReportSpam, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestReportSpam obj)
    {
        if (obj.Peer is null or TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await accessHashHelper2.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerId <= 0 || peer.PeerType == PeerType.Self || peer.PeerId == input.UserId)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (peer!.PeerType == PeerType.User)
        {
            if (await userAppService.GetAsync(peer.PeerId) == null)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }
        }
        else if (peer.PeerType is PeerType.Channel or PeerType.Chat)
        {
            var channel = await channelAppService.GetAsync(peer.PeerId);
            if (channel == null || channel.IsDeleted)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            if (await channelAppService.SendRpcErrorIfNotChannelMemberAsync(input, peer.PeerId))
            {
                return null!;
            }
        }

        await stateStore.SaveReportAsync(input.UserId, peer, nameof(TInputReportReasonSpam), string.Empty, CurrentDate);
        await stateStore.MarkSpamReportedAsync(input.UserId, peer, CurrentDate);
        await peerSettingsService.PushUpdateAsync(input.UserId, peer, excludeAuthKeyId: input.PermAuthKeyId, layer: input.Layer);

        return new TBoolTrue();
    }
}
