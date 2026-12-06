using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Schema;
using MyTelegram.Schema.Premium;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Premium;

/// <summary>
/// Returns the list of boosts that were applied to a channel/supergroup by a specific user (admins only).
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 USER_ID_INVALID The provided user id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/premium.getUserBoosts"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class GetUserBoostsHandler(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IChannelAppService channelAppService,
    IUserAppService userAppService,
    IUserConverterService userConverterService,
    IChannelAdminRightsChecker channelAdminRightsChecker)
    : RpcResultObjectHandler<RequestGetUserBoosts, IBoostsList>
{
    protected override async Task<IBoostsList> HandleCoreAsync(IRequestInput input, RequestGetUserBoosts obj)
    {
        await accessHashHelper2.CheckAccessHashAsync(input, obj.Peer);
        await accessHashHelper2.CheckAccessHashAsync(input, obj.UserId);

        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerType != PeerType.Channel)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var targetUserPeer = peerHelper.GetPeer(obj.UserId, input.UserId);
        if (targetUserPeer == null ||
            targetUserPeer.PeerType is not (PeerType.User or PeerType.Self) ||
            targetUserPeer.PeerId <= 0)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        var channelId = peer!.PeerId;
        var targetUserId = targetUserPeer!.PeerId;

        var channel = await channelAppService.GetAsync((long?)channelId);
        if (channel == null || channel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        }

        await channelAdminRightsChecker.CheckAdminRightAsync(channelId, input.UserId, _ => true);

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var collection = mongoDatabase.GetCollection<BsonDocument>(BoostSlotHelper.CollectionName);

        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("ChannelId", channelId),
            Builders<BsonDocument>.Filter.Eq("UserId", targetUserId));

        var rawDocs = await collection.Find(filter).ToListAsync();
        var active = rawDocs
            .Select(BoostDocumentReader.Parse)
            .Where(b => b.IsActive(now) && !b.Unclaimed)
            .OrderByDescending(b => b.Date)
            .ThenByDescending(b => b.Id, StringComparer.Ordinal)
            .ToList();

        var boosts = active.Select(b => (IBoost)b.ToTBoost(input.UserId)).ToList();
        var totalMultipliedCount = active.Sum(b => b.Multiplier);

        var users = new List<IUser>();
        var userReadModel = await userAppService.GetAsync((long?)targetUserId);
        if (userReadModel != null)
        {
            users.Add(userConverterService.ToUser(input, userReadModel, layer: input.Layer));
        }

        return new TBoostsList
        {
            Count = totalMultipliedCount,
            Boosts = new TVector<IBoost>(boosts),
            Users = new TVector<IUser>(users)
        };
    }
}
