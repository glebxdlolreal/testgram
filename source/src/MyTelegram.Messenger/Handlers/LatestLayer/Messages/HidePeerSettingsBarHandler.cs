using MyTelegram.Domain.Aggregates.PeerSetting;
using MyTelegram.Messenger.Services.ActionBar;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Should be called after the user hides the <a href="https://corefork.telegram.org/api/action-bar">report spam/add as contact bar</a> of a new chat, effectively prevents the user from executing the actions specified in the <a href="https://corefork.telegram.org/api/action-bar">action bar »</a>.
/// Possible errors
/// Code Type Description
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.hidePeerSettingsBar"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class HidePeerSettingsBarHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IPeerSettingsStateStore stateStore,
    IPeerSettingsService peerSettingsService,
    ICommandBus commandBus)
    : RpcResultObjectHandler<RequestHidePeerSettingsBar, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestHidePeerSettingsBar obj)
    {
        if (obj.Peer is null or TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await accessHashHelper2.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerId <= 0)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (peer!.PeerType == PeerType.Self || peer.PeerId == input.UserId)
        {
            return new TBoolTrue();
        }

        if (peer.PeerType == PeerType.User)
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
        }

        await stateStore.MarkBarHiddenAsync(input.UserId, peer, CurrentDate);

        var command = new HidePeerSettingsBarCommand(
            PeerSettingsId.Create(input.UserId, peer.PeerId),
            input.ToRequestInfo(),
            peer.PeerId);
        await commandBus.PublishAsync(command);

        await peerSettingsService.PushUpdateAsync(input.UserId, peer, excludeAuthKeyId: input.PermAuthKeyId, layer: input.Layer);
        return new TBoolTrue();
    }
}
