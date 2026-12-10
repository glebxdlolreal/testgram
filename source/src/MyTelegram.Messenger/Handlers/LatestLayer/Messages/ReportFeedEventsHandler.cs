using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Reports client-side feed interaction and impression telemetry events.
/// Possible errors
/// Code Type Description
/// 400 MESSAGE_ID_INVALID The provided message id or event payload is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.reportFeedEvents" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ReportFeedEventsHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestReportFeedEvents, IBool>
{
    public const string CollectionName = "feed_events";

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestReportFeedEvents obj)
    {
        if (obj.Events == null || obj.Events.Count == 0)
        {
            return new TBoolTrue();
        }

        var now = DateTime.UtcNow;
        var checkedPeers = new HashSet<(PeerType PeerType, long PeerId)>();
        var documents = new List<BsonDocument>(obj.Events.Count);

        foreach (var item in obj.Events)
        {
            if (item is not TInputFeedEvent entry ||
                entry.MsgId < 0 ||
                string.IsNullOrWhiteSpace(entry.Action) ||
                string.IsNullOrWhiteSpace(entry.Surface) ||
                entry.DurationMs < 0)
            {
                RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
                return null!;
            }

            if (entry.Peer is null or TInputPeerEmpty)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                return null!;
            }

            var peer = peerHelper.GetPeer(entry.Peer, input.UserId);
            if (peer == null || peer.PeerId <= 0 || peer.PeerType == PeerType.Empty)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                return null!;
            }

            if (checkedPeers.Add((peer.PeerType, peer.PeerId)))
            {
                await accessHashHelper2.CheckAccessHashAsync(input, entry.Peer);
            }

            var document = new BsonDocument
            {
                ["user_id"] = input.UserId,
                ["peer_type"] = (int)peer.PeerType,
                ["peer_id"] = peer.PeerId,
                ["msg_id"] = entry.MsgId,
                ["action"] = entry.Action,
                ["surface"] = entry.Surface,
                ["date"] = CurrentDate,
                ["created_at"] = now
            };

            if (entry.RecommendationId.HasValue)
            {
                document["recommendation_id"] = entry.RecommendationId.Value;
            }

            if (entry.RecommendationRank.HasValue)
            {
                document["recommendation_rank"] = entry.RecommendationRank.Value;
            }

            if (entry.RecommendationRole != null)
            {
                document["recommendation_role"] = entry.RecommendationRole;
            }

            if (entry.Kind != null)
            {
                document["kind"] = entry.Kind;
            }

            if (entry.DurationMs.HasValue)
            {
                document["duration_ms"] = entry.DurationMs.Value;
            }

            if (entry.EventTime.HasValue)
            {
                document["event_time"] = entry.EventTime.Value;
            }

            if (entry.RandomId.HasValue)
            {
                document["random_id"] = entry.RandomId.Value;
            }

            documents.Add(document);
        }

        await mongoDatabase.GetCollection<BsonDocument>(CollectionName).InsertManyAsync(documents);

        return new TBoolTrue();
    }
}
