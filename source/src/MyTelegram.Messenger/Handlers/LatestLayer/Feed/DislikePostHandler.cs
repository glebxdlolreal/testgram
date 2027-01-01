using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Feed;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/feed.dislikePost" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ?] [Bot ?] [Anonymous ?]
/// </remarks>
internal sealed class DislikePostHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IQueryProcessor queryProcessor,
    IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Feed.RequestDislikePost, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Feed.RequestDislikePost obj)
    {
        if (obj.MsgId <= 0 || obj.Peer is null or TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerId <= 0 || peer.PeerType == PeerType.Empty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await accessHashHelper2.CheckAccessHashAsync(input, obj.Peer);
        var message = await queryProcessor.ProcessAsync(
            new GetMessageByPeerIdAndMessageIdQuery(peer!.PeerId, obj.MsgId));
        if (peer!.PeerType != PeerType.Channel || message is not { Post: true, PublicPosts: true })
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var id = $"{input.UserId}:{(int)peer.PeerType}:{peer.PeerId}:{obj.MsgId}";
        var collection = mongoDatabase.GetCollection<BsonDocument>("feed_events");
        await collection.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", id),
            new BsonDocument
            {
                ["_id"] = id,
                ["user_id"] = input.UserId,
                ["peer_type"] = (int)peer.PeerType,
                ["peer_id"] = peer.PeerId,
                ["msg_id"] = obj.MsgId,
                ["action"] = "dislike",
                ["surface"] = "feed",
                ["date"] = CurrentDate,
                ["created_at"] = DateTime.UtcNow
            },
            new ReplaceOptions { IsUpsert = true });

        return new TBoolTrue();
    }
}
