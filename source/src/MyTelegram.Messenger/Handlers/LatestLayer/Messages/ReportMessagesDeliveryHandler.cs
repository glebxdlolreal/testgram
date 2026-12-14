using MyTelegram.Messenger.Services.Push;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Used for <a href="https://telegram.org/blog/star-messages-gateway-2-0-and-more#save-even-more-on-user-verification">Telegram Gateway verification messages »</a>: indicate to the server that one or more <a href="https://corefork.telegram.org/constructor/message">message</a>s were received by the client, if requested by the <a href="https://corefork.telegram.org/constructor/message">message</a>.<strong>report_delivery_until_date</strong> flag or the equivalent flag in <a href="https://corefork.telegram.org/api/push-updates">push notifications</a>.
/// Possible errors
/// Code Type Description
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.reportMessagesDelivery"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ReportMessagesDeliveryHandler(IPushDeliveryReceiptStore deliveryReceiptStore, IPeerHelper peerHelper,
    IQueryProcessor queries, IChannelAppService channels, IAccessHashHelper2 hashes)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestReportMessagesDelivery, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestReportMessagesDelivery obj)
    {
        await hashes.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerId <= 0) RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        var ids = obj.Id.Distinct().ToList();
        var channel = peer!.PeerType == PeerType.Channel;
        var ownTopicOnly = false;
        if (channel)
        {
            var target = await channels.GetAsync((long?)peer.PeerId);
            if (target == null) RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            if (await channels.SendRpcErrorIfNotChannelMemberAsync(input, target!)) return null!;
            ownTopicOnly = target!.IsMonoforum &&
                !await MonoforumAccessHelper.CanManageAllTopicsAsync(target, input.UserId, channels);
        }
        var owner = channel ? peer.PeerId : input.UserId;
        var messages = await queries.ProcessAsync(new GetMessagesByOwnerAndMessageIdListQuery(owner, ids));
        if (messages.Count != ids.Count || messages.Any(row => row.OwnerPeerId != owner || row.ToPeerId != peer.PeerId ||
                row.ToPeerType != peer.PeerType || (!channel && row.Out) ||
                (ownTopicOnly && !MonoforumAccessHelper.IsOwnTopic(row.SavedPeerId, input.UserId))))
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        foreach (var id in ids) await deliveryReceiptStore.MarkDeliveredAsync(input.UserId, peer, id);

        return new TBoolTrue();
    }
}
