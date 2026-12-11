using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Communities;

/// <summary>Creates a community linked to a chat the caller owns. See https://core.telegram.org/method/communities.create</summary>
internal sealed class CreateHandler(IMongoDatabase database, IAccessHashHelper2 hashes, IPeerHelper peers,
    IChannelAppService channels, IIdGenerator ids)
    : RpcResultObjectHandler<Schema.Communities.RequestCreate, IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, Schema.Communities.RequestCreate obj)
    {
        if (string.IsNullOrWhiteSpace(obj.Title) || obj.Title.Length > 128)
            RpcErrors.RpcErrors400.ChatTitleEmpty.ThrowRpcError();
        await hashes.CheckAccessHashAsync(input, obj.Peer);
        var peer = peers.GetPeer(obj.Peer, input.UserId);
        if (peer.PeerType != PeerType.Channel)
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        var channel = await channels.GetAsync((long?)peer.PeerId);
        if (channel == null || channel.IsDeleted || channel.IsMonoforum)
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        if (channel!.CreatorId != input.UserId)
            RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();

        var id = await ids.NextLongIdAsync(IdType.ChannelId);
        var row = new BsonDocument
        {
            ["_id"] = peer.PeerId, ["CommunityId"] = id, ["CreatorId"] = input.UserId, ["Title"] = obj.Title,
            ["About"] = obj.About ?? string.Empty, ["Hidden"] = obj.Hidden, ["Date"] = CurrentDate
        };
        try
        {
            await database.GetCollection<BsonDocument>("communities").InsertOneAsync(row);
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        }

        return new TUpdates
        {
            Chats = [GetJoinedCommunitiesHandler.ToChat(row, input, hashes)], Users = [],
            Updates = [new TUpdateChannel { ChannelId = peer.PeerId }], Date = CurrentDate
        };
    }
}
