using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Deletes communication history.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 CHAT_REVOKE_DATE_UNSUPPORTED <code>min_date</code> and <code>max_date</code> are not available for using with non-user peers.
/// 400 MAX_DATE_INVALID The specified maximum date is invalid.
/// 400 MESSAGE_ID_INVALID The provided message id is invalid.
/// 400 MIN_DATE_INVALID The specified minimum date is invalid.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.deleteHistory"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class DeleteHistoryHandler(ICommandBus commandBus, //IRandomHelper randomHelper,
 IPeerHelper peerHelper, IQueryProcessor queryProcessor, IPtsHelper ptsHelper, IMongoDatabase mongoDatabase) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestDeleteHistory, MyTelegram.Schema.Messages.IAffectedHistory>
{
    protected override async Task<IAffectedHistory> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestDeleteHistory obj)
    {
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        var hasDateRange = obj.MinDate > 0 || obj.MaxDate > 0;
        var isPrivatePeer = peer.PeerType is PeerType.User or PeerType.Self;
        if (!isPrivatePeer)
        {
            if (hasDateRange)
            {
                RpcErrors.RpcErrors400.ChatRevokeDateUnsupported.ThrowRpcError();
            }

            // The history of channels/supergroups is deleted with channels.deleteHistory
            if (peer.PeerType != PeerType.Chat)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }
        }

        var pageSize = MyTelegramConsts.ClearHistoryDefaultPageSize;
        var maxId = obj.MaxId;
        if (maxId > 0)
        {
            maxId = maxId + 1;
        }

        var messageItemsToBeDeleted = await queryProcessor.ProcessAsync(new GetMessageItemListToBeDeletedQuery2(input.UserId, peer.PeerId, maxId, pageSize, obj.Revoke));
        if (messageItemsToBeDeleted.Count == 0)
        {
            var cachedPts = (await ptsHelper.GetPtsForUserAsync(input.UserId))?.Pts ?? ptsHelper.GetCachedPts(input.UserId);
            return new TAffectedHistory
            {
                Offset = 0,
                Pts = cachedPts,
                PtsCount = 0
            };
        }

        var isLastBatch = messageItemsToBeDeleted.Count(p => p.OwnerUserId == input.UserId) < pageSize;
        var isSavedMessages = SavedMessagesHelper.IsSavedMessagesPeer(peer, input.UserId);
        int? newTopMessageId = null;
        var hasSavedReactionTags = false;
        if (isSavedMessages)
        {
            var deletingIds = messageItemsToBeDeleted
                .Where(p => p.OwnerUserId == input.UserId)
                .Select(p => p.MessageId)
                .ToList();
            newTopMessageId = await queryProcessor.ProcessAsync(new GetTopMessageIdQuery(input.UserId, deletingIds, input.UserId));
            var fb = Builders<BsonDocument>.Filter;
            hasSavedReactionTags = await mongoDatabase
                .GetCollection<BsonDocument>("eventflow-messagereadmodel")
                .Find(fb.And(
                    fb.Eq("OwnerPeerId", input.UserId),
                    fb.In("MessageId", deletingIds),
                    fb.Exists("Reactions.0")))
                .Limit(1)
                .AnyAsync();
        }

        var command = new StartDeleteHistoryCommand(TempId.New, input.ToRequestInfo(), messageItemsToBeDeleted, obj.Revoke, obj.Revoke, false, newTopMessageId, isLastBatch: isLastBatch, isSavedMessages: isSavedMessages, hasSavedReactionTags: hasSavedReactionTags);
        await commandBus.PublishAsync(command);
        return null !;
    }
}