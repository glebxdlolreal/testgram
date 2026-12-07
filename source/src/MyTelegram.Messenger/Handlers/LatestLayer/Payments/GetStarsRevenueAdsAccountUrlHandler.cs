using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;
/// <summary>
/// Returns a URL for a Telegram Ad platform account that can be used to set up advertisements for channel/bot in <code>peer</code>, paid using the Telegram Stars owned by the specified <code>peer</code>, see <a href="https://corefork.telegram.org/api/stars#paying-for-ads">here »</a> for more info.
/// Possible errors
/// Code Type Description
/// 403 CHAT_WRITE_FORBIDDEN You can't write in this chat.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getStarsRevenueAdsAccountUrl"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// The ad platform is external; its address comes from <see cref="StarsConfig.AdsAccountUrl"/>, and
/// without one the call fails with <c>UNSUPPORTED</c> after the ownership checks.
/// </remarks>
internal sealed class GetStarsRevenueAdsAccountUrlHandler(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    IAccessHashHelper2? accessHashHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetStarsRevenueAdsAccountUrl, MyTelegram.Schema.Payments.IStarsRevenueAdsAccountUrl>
{
    protected override async Task<MyTelegram.Schema.Payments.IStarsRevenueAdsAccountUrl> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetStarsRevenueAdsAccountUrl obj)
    {
        if (obj.Peer is null or TInputPeerEmpty or TInputPeerSelf)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (accessHashHelper != null)
        {
            await accessHashHelper.CheckAccessHashAsync(input, obj.Peer!);
        }

        // Ads are bought for a bot or channel the caller owns, never for a personal account.
        var peer = peerHelper.GetPeer(obj.Peer!, input.UserId);
        switch (peer?.PeerType)
        {
            case PeerType.User when peer.PeerId != input.UserId:
                var bot = await queryProcessor.ProcessAsync(new GetUserByIdQuery(peer.PeerId));
                if (bot?.Bot != true || bot.IsDeleted == true || !await StarsLedgerQuery.IsBotOwnerAsync(mongoDatabase, peer.PeerId, input.UserId))
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                break;
            case PeerType.Channel:
                var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(peer.PeerId));
                if (channel == null || channel.IsDeleted || channel.IsMonoforum)
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                if (channel!.CreatorId != input.UserId)
                {
                    RpcErrors.RpcErrors403.ChatWriteForbidden.ThrowRpcError();
                }

                break;
            default:
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                break;
        }

        var url = options.CurrentValue.Stars.AdsAccountUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            RpcErrors.RpcErrors400.Unsupported.ThrowRpcError();
        }

        return new MyTelegram.Schema.Payments.TStarsRevenueAdsAccountUrl { Url = url! };
    }
}