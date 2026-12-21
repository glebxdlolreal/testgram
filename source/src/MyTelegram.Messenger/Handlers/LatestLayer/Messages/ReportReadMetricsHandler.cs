using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Reports message view/read engagement metrics for a peer.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 MESSAGE_ID_INVALID The provided message id is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.reportReadMetrics"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ReportReadMetricsHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IChannelAppService channelAppService,
    IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestReportReadMetrics, IBool>
{
    public const string CollectionName = "read_metrics";

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestReportReadMetrics obj)
    {
        if (obj.Peer is null or TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await accessHashHelper2.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerId <= 0 || peer.PeerType == PeerType.Empty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (peer!.PeerType == PeerType.Channel)
        {
            var channel = await channelAppService.GetAsync((long?)peer.PeerId);
            if (channel == null || channel.IsDeleted)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }

            if (await channelAppService.SendRpcErrorIfNoReadAccessAsync(input, channel!))
            {
                return null!;
            }
        }

        if (obj.Metrics == null || obj.Metrics.Count == 0)
        {
            return new TBoolTrue();
        }

        var now = DateTime.UtcNow;
        var documents = new List<BsonDocument>(obj.Metrics.Count);
        foreach (var metric in obj.Metrics)
        {
            if (metric is not TInputMessageReadMetric entry ||
                entry.MsgId <= 0 ||
                entry.TimeInViewMs < 0 ||
                entry.ActiveTimeInViewMs < 0 ||
                entry.ActiveTimeInViewMs > entry.TimeInViewMs ||
                entry.HeightToViewportRatioPermille < 0 ||
                entry.SeenRangeRatioPermille is < 0 or > 1000)
            {
                RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
                return null!;
            }

            documents.Add(new BsonDocument
            {
                ["user_id"] = input.UserId,
                ["peer_type"] = (int)peer.PeerType,
                ["peer_id"] = peer.PeerId,
                ["msg_id"] = entry.MsgId,
                ["view_id"] = entry.ViewId,
                ["time_in_view_ms"] = entry.TimeInViewMs,
                ["active_time_in_view_ms"] = entry.ActiveTimeInViewMs,
                ["height_to_viewport_ratio_permille"] = entry.HeightToViewportRatioPermille,
                ["seen_range_ratio_permille"] = entry.SeenRangeRatioPermille,
                ["date"] = CurrentDate,
                ["created_at"] = now
            });
        }

        var collection = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        if (input.ReqMsgId == 0)
            await collection.InsertManyAsync(documents);
        else
            await collection.BulkWriteAsync(documents.Select((doc, index) =>
                new ReplaceOneModel<BsonDocument>(
                    new BsonDocument("_id", $"{input.UserId}:{input.SessionId}:{input.ReqMsgId}:{index}"), doc)
                { IsUpsert = true }));

        return new TBoolTrue();
    }
}
