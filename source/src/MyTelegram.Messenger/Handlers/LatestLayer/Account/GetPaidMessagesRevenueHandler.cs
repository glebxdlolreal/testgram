using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;
/// <summary>
/// Get the number of stars we have received from the specified user thanks to <a href="https://corefork.telegram.org/api/paid-messages">paid messages »</a>; the received amount will be equal to the sent amount multiplied by <a href="https://corefork.telegram.org/api/config#stars-paid-message-commission-permille">stars_paid_message_commission_permille</a> divided by 1000.
/// Possible errors
/// Code Type Description
/// 400 PARENT_PEER_INVALID The specified <code>parent_peer</code> is invalid.
/// 400 USER_ID_INVALID The provided user ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.getPaidMessagesRevenue"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetPaidMessagesRevenueHandler(
    IMongoDatabase database,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IUserAppService userAppService,
    IChannelAppService channelAppService) : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestGetPaidMessagesRevenue, MyTelegram.Schema.Account.IPaidMessagesRevenue>
{
    protected override async Task<MyTelegram.Schema.Account.IPaidMessagesRevenue> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Account.RequestGetPaidMessagesRevenue obj)
    {
        await accessHashHelper2.CheckAccessHashAsync(input, obj.UserId);

        var targetUserPeer = peerHelper.GetPeer(obj.UserId, input.UserId);
        if (targetUserPeer == null ||
            targetUserPeer.PeerType is not (PeerType.User or PeerType.Self) ||
            targetUserPeer.PeerId <= 0)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        var targetUserId = targetUserPeer!.PeerId;
        var targetUser = await userAppService.GetAsync((long?)targetUserId);
        if (targetUser == null)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        // Validate optional parent peer (must be an existing monoforum channel where caller is creator or admin)
        long? parentPeerId = null;
        if (obj.ParentPeer != null)
        {
            await accessHashHelper2.CheckAccessHashAsync(input, obj.ParentPeer);
            var peer = peerHelper.GetPeer(obj.ParentPeer, input.UserId);
            if (peer == null || peer.PeerType != PeerType.Channel)
            {
                RpcErrors.RpcErrors400.ParentPeerInvalid.ThrowRpcError();
            }

            var parentChannel = await channelAppService.GetAsync((long?)peer!.PeerId);
            var isAuthorized = parentChannel != null &&
                               !parentChannel.IsDeleted &&
                               parentChannel.IsMonoforum &&
                               (parentChannel.CreatorId == input.UserId ||
                                (parentChannel.AdminList?.Any(a => a.UserId == input.UserId) ?? false));
            if (!isAuthorized)
            {
                RpcErrors.RpcErrors400.ParentPeerInvalid.ThrowRpcError();
            }

            parentPeerId = peer.PeerId;
        }

        // Query paid messages revenue
        var revenueCol = database.GetCollection<BsonDocument>("paid_messages_revenue");
        var fb = Builders<BsonDocument>.Filter;
        FilterDefinition<BsonDocument> revenueFilter;
        if (parentPeerId.HasValue)
        {
            revenueFilter = fb.And(
                fb.Eq("SenderUserId", targetUserId),
                fb.Eq("Refunded", false),
                fb.Eq("ParentPeerId", parentPeerId.Value));
        }
        else
        {
            revenueFilter = fb.And(
                fb.Eq("ReceiverUserId", input.UserId),
                fb.Eq("SenderUserId", targetUserId),
                fb.Eq("Refunded", false),
                fb.Or(
                    fb.Eq("ParentPeerId", BsonNull.Value),
                    fb.Exists("ParentPeerId", false)));
        }

        var revenueRecords = await revenueCol.Find(revenueFilter).ToListAsync();
        var totalStars = revenueRecords.Sum(r => StarsBalanceHelper.ReadBsonLong(r, "StarsAmount"));

        return new TPaidMessagesRevenue { StarsAmount = totalStars };
    }
}