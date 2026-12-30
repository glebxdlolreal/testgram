using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.Themes;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>Sets a profile or channel's QR theme. See https://corefork.telegram.org/method/messages.setShareTheme</summary>
internal sealed class SetShareThemeHandler(IMongoDatabase database, IPeerHelper peers, IAccessHashHelper2 hashes,
    IChannelAdminRightsChecker rights, IStarGiftAccessService gifts, IChannelAppService channels)
    : RpcResultObjectHandler<RequestSetShareTheme, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestSetShareTheme obj)
    {
        await hashes.CheckAccessHashAsync(input, obj.Peer);
        var peer = peers.GetPeer(obj.Peer, input.UserId);
        if (peer.PeerType == PeerType.Channel)
        {
            await ShareThemeStore.RequirePublicChannelAsync(channels, peer.PeerId);
            await rights.CheckAdminRightAsync(peer.PeerId, input.UserId, r => r.ChangeInfo);
        }
        else if (peer.PeerType is not (PeerType.User or PeerType.Self) || peer.PeerId != input.UserId)
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();

        await ShareThemeStore.SaveAsync(database, gifts, input, peer, obj.Theme);
        return new TBoolTrue();
    }
}
