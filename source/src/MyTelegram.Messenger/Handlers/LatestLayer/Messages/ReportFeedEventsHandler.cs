using MyTelegram.Messenger.Services.Feed;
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
    IQueryProcessor queryProcessor,
    IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestReportFeedEvents, IBool>
{
    public const string CollectionName = "feed_events";

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestReportFeedEvents obj)
    {
        if (obj.Events == null || obj.Events.Count > 100)
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        if (obj.Events.Count == 0) return new TBoolTrue();

        var now = DateTime.UtcNow;
        var recommendations = obj.Events.OfType<TInputFeedEvent>()
            .Where(e => e.RecommendationId.HasValue).Select(e => e.RecommendationId!.Value).Distinct().ToList();
        var filter = Builders<BsonDocument>.Filter;
        var known = new Dictionary<long, Dictionary<(long Peer, int Msg), string>>();
        if (recommendations.Count > 0)
        {
            var rows = await mongoDatabase.GetCollection<BsonDocument>(FeedRecommendations.Collection)
                .Find(filter.In("_id", recommendations) & filter.Eq("user_id", input.UserId) & filter.Gt("expires_at", now))
                .ToListAsync();
            foreach (var row in rows)
                known[row["_id"].ToInt64()] = row["items"].AsBsonArray
                    .ToDictionary(x => (x["peer_id"].ToInt64(), x["msg_id"].ToInt32()),
                        x => x.AsBsonDocument.GetValue("role", "opened").AsString);
        }
        var window = CurrentDate / 60;
        var checkedPeers = new HashSet<(PeerType PeerType, long PeerId)>();
        var validated = new List<(TInputFeedEvent Entry, Peer Peer)>(obj.Events.Count);

        foreach (var item in obj.Events)
        {
            if (item is not TInputFeedEvent entry ||
                entry.MsgId < 0 ||
                (entry.MsgId == 0 && entry.Action is not ("open_channel" or "hide_channel")) ||
                (entry.RecommendationId is <= 0) ||
                (entry.RecommendationRank is <= 0) ||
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
            if (peer == null || peer.PeerId <= 0 || peer.PeerType != PeerType.Channel)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                return null!;
            }

            if (checkedPeers.Add((peer.PeerType, peer.PeerId)))
                await accessHashHelper2.CheckAccessHashAsync(input, entry.Peer);
            validated.Add((entry, peer));
        }

        var existingPosts = new Dictionary<long, HashSet<int>>();
        foreach (var group in validated.GroupBy(item => item.Peer.PeerId))
        {
            var messageIds = group.Select(item => item.Entry.MsgId).Where(id => id > 0).Distinct().ToList();
            var posts = messageIds.Count == 0 ? [] : await queryProcessor.ProcessAsync(
                new GetMessagesByOwnerAndMessageIdListQuery(group.Key, messageIds));
            existingPosts[group.Key] = posts.Where(post => post.Post).Select(post => post.MessageId).ToHashSet();
        }

        var documents = new List<BsonDocument>(obj.Events.Count);

        foreach (var (entry, peer) in validated)
        {
            if (entry.MsgId > 0 && (!existingPosts.TryGetValue(peer.PeerId, out var ids) || !ids.Contains(entry.MsgId)))
                RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();

            var document = new BsonDocument
            {
                ["_id"] = $"event:{input.UserId}:{input.PermAuthKeyId}:{(int)peer.PeerType}:{peer.PeerId}:{entry.MsgId}:{window}:{entry.Action}",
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
                var id = entry.RecommendationId.Value;
                document["recommendation_id"] = id;
                // https://corefork.telegram.org/api/feed: neighbours are other posts of the same channel.
                var role = "unknown";
                if (peer.PeerType == PeerType.Channel && known.TryGetValue(id, out var posts))
                {
                    if (posts.TryGetValue((peer.PeerId, entry.MsgId), out var itemRole))
                        role = entry.RecommendationRole == "preview" ? "preview" : itemRole;
                }
                document["recommendation_role"] = role;
            }

            if (entry.RecommendationRank.HasValue)
            {
                document["recommendation_rank"] = entry.RecommendationRank.Value;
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

        try
        {
            await mongoDatabase.GetCollection<BsonDocument>(CollectionName).InsertManyAsync(
                documents.DistinctBy(d => d["_id"]), new InsertManyOptions { IsOrdered = false });
        }
        catch (MongoBulkWriteException<BsonDocument> ex) when (ex.WriteConcernError == null &&
            ex.UnprocessedRequests.Count == 0 && ex.WriteErrors.Count > 0 &&
            ex.WriteErrors.All(e => e.Category == ServerErrorCategory.DuplicateKey))
        {
            // A retry or another session has already reported these events in this minute.
        }

        return new TBoolTrue();
    }
}
