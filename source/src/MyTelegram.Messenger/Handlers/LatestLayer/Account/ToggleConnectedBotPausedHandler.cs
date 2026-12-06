using MyTelegram.Messenger.Services.Business;
using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Schema.Account;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;
/// <summary>
/// Pause or unpause a specific chat, temporarily disconnecting it from all <a href="https://corefork.telegram.org/api/bots/connected-business-bots">business bots »</a>.
/// Possible errors
/// Code Type Description
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.toggleConnectedBotPaused"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ToggleConnectedBotPausedHandler(
    IAccessHashHelper2 accessHashHelper,
    IPeerHelper peerHelper,
    IUserAppService userAppService,
    IBusinessConnectionStore connectionStore,
    IPeerSettingsService peerSettingsService)
    : RpcResultObjectHandler<RequestToggleConnectedBotPaused, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestToggleConnectedBotPaused obj)
    {
        if (obj.Peer is null or TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerType != PeerType.User || peer.PeerId <= 0 || peer.PeerId == input.UserId)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var targetUser = await userAppService.GetAsync(peer!.PeerId);
        if (targetUser == null || targetUser.Bot || targetUser.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var connection = await connectionStore.GetByUserAsync(input.UserId);
        if (connection == null)
        {
            RpcErrors.RpcErrors400.BotNotConnectedYet.ThrowRpcError();
        }

        await connectionStore.SetPausedAsync(input.UserId, peer.PeerId, obj.Paused);
        await peerSettingsService.PushUpdateAsync(input.UserId, peer, layer: input.Layer);
        return new TBoolTrue();
    }
}
