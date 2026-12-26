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
internal sealed class DeleteHistoryHandler(ICommandBus commandBus, IAccessHashHelper2 accessHashHelper,
 IPeerHelper peerHelper, IQueryProcessor queryProcessor, IPtsHelper ptsHelper, IMongoDatabase mongoDatabase) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestDeleteHistory, MyTelegram.Schema.Messages.IAffectedHistory>
{
    protected override async Task<IAffectedHistory> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestDeleteHistory obj)
    {
        if (obj.MaxId < 0)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }
        if (obj.MinDate < 0)
        {
            RpcErrors.RpcErrors400.MinDateInvalid.ThrowRpcError();
        }
        if (obj.MaxDate < 0 || (obj.MaxDate > 0 && obj.MinDate > obj.MaxDate))
        {
            RpcErrors.RpcErrors400.MaxDateInvalid.ThrowRpcError();
        }
        await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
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

        var removeEmptyDialog = !obj.JustClear && !hasDateRange && peer.PeerType == PeerType.User &&
                                peer.PeerId != input.UserId;
        var pageSize = MyTelegramConsts.ClearHistoryDefaultPageSize;
        var messageItemsToBeDeleted = await queryProcessor.ProcessAsync(new GetMessageItemListToBeDeletedQuery2(
            input.UserId, peer.PeerId, obj.MaxId, pageSize, obj.Revoke, peer.PeerType, obj.MinDate ?? 0, obj.MaxDate ?? 0));
        if (messageItemsToBeDeleted.Count == 0)
        {
            if (removeEmptyDialog)
            {
                var dialogId = DialogId.Create(input.UserId, peer);
                var dialog = await queryProcessor.ProcessAsync(new GetDialogByIdQuery(dialogId.Value));
                if (dialog is { IsDeleted: false, TopMessage: 0 })
                {
                    await commandBus.PublishAsync(new UpdateDialogTopMessageIdCommand(dialogId, 0, true, 0));
                }
            }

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
        int? otherTop = null;
        if (isPrivatePeer)
        {
            var deletingIds = messageItemsToBeDeleted
                .Where(p => p.OwnerUserId == input.UserId)
                .Select(p => p.MessageId)
                .ToList();
            newTopMessageId = await queryProcessor.ProcessAsync(new GetTopMessageIdQuery(input.UserId, deletingIds, peer.PeerId));
            if (obj.Revoke && !isSavedMessages)
            {
                var otherIds = messageItemsToBeDeleted.Where(p => p.OwnerUserId == peer.PeerId).Select(p => p.MessageId).ToList();
                isLastBatch &= otherIds.Count < pageSize;
                otherTop = await queryProcessor.ProcessAsync(new GetTopMessageIdQuery(peer.PeerId, otherIds, input.UserId));
            }
        }
        if (isSavedMessages)
        {
            var deletingIds = messageItemsToBeDeleted.Select(p => p.MessageId).ToList();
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

        var command = new StartDeleteHistoryCommand(TempId.New, input.ToRequestInfo(), messageItemsToBeDeleted, obj.Revoke, obj.Revoke, false, newTopMessageId, isLastBatch: isLastBatch, isSavedMessages: isSavedMessages, hasSavedReactionTags: hasSavedReactionTags,
            newTopMessageIdForOtherParticipant: otherTop, removeEmptyDialog: removeEmptyDialog && newTopMessageId == 0);
        await commandBus.PublishAsync(command);
        return null !;
    }
}