using MyTelegram.Messenger.Services.ActionBar;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;
/// <summary>
/// Report a peer for violation of telegram's Terms of Service
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.reportPeer"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ReportPeerHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IPeerSettingsStateStore stateStore,
    IPeerSettingsService peerSettingsService,
    ILogger<ReportPeerHandler> logger)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestReportPeer, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Account.RequestReportPeer obj)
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

        var reasonName = obj.Reason?.GetType().Name ?? "Unknown";
        await stateStore.SaveReportAsync(input.UserId, peer, reasonName, obj.Message ?? string.Empty, CurrentDate);
        logger.LogInformation("User {UserId} reported peer {PeerType}:{PeerId} for {Reason}",
            input.UserId, peer.PeerType, peer.PeerId, reasonName);

        if (obj.Reason is TInputReportReasonSpam)
        {
            await stateStore.MarkSpamReportedAsync(input.UserId, peer, CurrentDate);
            await peerSettingsService.PushUpdateAsync(input.UserId, peer, excludeAuthKeyId: input.PermAuthKeyId, layer: input.Layer);
        }
        else if (obj.Reason is TInputReportReasonGeoIrrelevant)
        {
            await stateStore.MarkGeoReportedAsync(input.UserId, peer, CurrentDate);
            await peerSettingsService.PushUpdateAsync(input.UserId, peer, excludeAuthKeyId: input.PermAuthKeyId, layer: input.Layer);
        }

        return new TBoolTrue();
    }
}
