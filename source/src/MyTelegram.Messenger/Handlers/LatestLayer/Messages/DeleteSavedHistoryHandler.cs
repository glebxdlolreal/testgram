using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Deletes messages from a <a href="https://corefork.telegram.org/api/monoforum">monoforum topic »</a>, or deletes messages forwarded from a specific peer to <a href="https://corefork.telegram.org/api/saved-messages">saved messages »</a>.
/// Possible errors
/// Code Type Description
/// 400 MAX_DATE_INVALID The specified maximum date is invalid.
/// 400 MIN_DATE_INVALID The specified minimum date is invalid.
/// 400 PARENT_PEER_INVALID The specified <code>parent_peer</code> is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.deleteSavedHistory"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class DeleteSavedHistoryHandler(
    ICommandBus commandBus,
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IChannelAppService channelAppService,
    ISavedDialogAppService savedDialogAppService,
    IPtsHelper ptsHelper,
    IQueryProcessor queryProcessor) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestDeleteSavedHistory, MyTelegram.Schema.Messages.IAffectedHistory>
{
    protected override async Task<MyTelegram.Schema.Messages.IAffectedHistory> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestDeleteSavedHistory obj)
    {
        if (obj.MinDate is < 0)
        {
            RpcErrors.RpcErrors400.MinDateInvalid.ThrowRpcError();
        }

        if (obj.MaxDate is < 0)
        {
            RpcErrors.RpcErrors400.MaxDateInvalid.ThrowRpcError();
        }

        if (obj.MinDate is > 0 && obj.MaxDate is > 0 && obj.MinDate.Value > obj.MaxDate.Value)
        {
            RpcErrors.RpcErrors400.MaxDateInvalid.ThrowRpcError();
        }

        if (obj.Peer is TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerType == PeerType.Empty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var pageSize = MyTelegramConsts.ClearHistoryDefaultPageSize;

        if (obj.ParentPeer != null)
        {
            if (obj.ParentPeer is TInputPeerEmpty)
            {
                RpcErrors.RpcErrors400.ParentPeerInvalid.ThrowRpcError();
            }

            await accessHashHelper.CheckAccessHashAsync(input, obj.ParentPeer);
            var parentPeer = peerHelper.GetPeer(obj.ParentPeer, input.UserId);
            if (parentPeer == null || parentPeer.PeerType != PeerType.Channel)
            {
                RpcErrors.RpcErrors400.ParentPeerInvalid.ThrowRpcError();
            }

            var monoforum = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(parentPeer!.PeerId));
            if (monoforum == null || !monoforum.IsMonoforum)
            {
                RpcErrors.RpcErrors400.ParentPeerInvalid.ThrowRpcError();
            }

            await MonoforumAccessHelper.EnsureCanReadTopicAsync(monoforum!, peer!, input.UserId, channelAppService);

            var normalizedTopicPeer = SavedMessagesHelper.NormalizeSavedPeer(peer!, input.UserId);
            var fb = Builders<BsonDocument>.Filter;
            var filter = fb.And(
                fb.Eq("OwnerPeerId", monoforum!.ChannelId),
                fb.Eq("SavedPeerId.PeerType", (int)normalizedTopicPeer.PeerType),
                fb.Eq("SavedPeerId.PeerId", normalizedTopicPeer.PeerId));

            if (obj.MaxId > 0)
            {
                filter &= fb.Lte("MessageId", obj.MaxId);
            }

            if (obj.MinDate is > 0)
            {
                filter &= fb.Gte("Date", obj.MinDate.Value);
            }

            if (obj.MaxDate is > 0)
            {
                filter &= fb.Lte("Date", obj.MaxDate.Value);
            }

            var messagesCol = mongoDatabase.GetCollection<BsonDocument>("eventflow-messagereadmodel");
            var docs = await messagesCol
                .Find(filter)
                .Sort(Builders<BsonDocument>.Sort.Descending("MessageId"))
                .Limit(pageSize + 1)
                .Project(Builders<BsonDocument>.Projection.Include("MessageId"))
                .ToListAsync();

            if (docs.Count == 0)
            {
                var currentPts = (await queryProcessor.ProcessAsync(new GetPtsByPeerIdQuery(monoforum.ChannelId)))?.Pts ?? monoforum.Pts;
                return new TAffectedHistory
                {
                    Pts = currentPts,
                    PtsCount = 0,
                    Offset = 0
                };
            }

            var hasMore = docs.Count > pageSize;
            var batchIds = docs.Take(pageSize).Select(d => d["MessageId"].AsInt32).ToList();
            var newTopMessageId = await queryProcessor.ProcessAsync(new GetTopMessageIdQuery(monoforum.ChannelId, batchIds));

            var monoCmd = new StartDeleteParticipantHistoryCommand(
                TempId.New,
                input.ToRequestInfo(),
                monoforum.ChannelId,
                batchIds,
                newTopMessageId,
                isLastBatch: !hasMore);
            await commandBus.PublishAsync(monoCmd);
            return null!;
        }

        // Saved Messages subdialog deletion (parent_peer == null) via EventFlow DeleteMessagesSaga4.
        var batch = await savedDialogAppService.GetSavedMessagesForDeleteAsync(
            input.UserId,
            peer!,
            obj.MaxId,
            obj.MinDate ?? 0,
            obj.MaxDate ?? 0,
            pageSize);

        if (batch.Items.Count == 0)
        {
            return new TAffectedHistory
            {
                Pts = (await ptsHelper.GetPtsForUserAsync(input.UserId))?.Pts ?? ptsHelper.GetCachedPts(input.UserId),
                PtsCount = 0,
                Offset = 0
            };
        }

        var command = new StartDeleteHistoryCommand(
            TempId.New,
            input.ToRequestInfo(),
            batch.Items,
            revoke: false,
            deleteGroupMessagesForEveryone: false,
            isDeletePhoneCallHistory: false,
            newTopMessageId: batch.NewTopMessageId,
            isLastBatch: !batch.HasMore,
            isSavedMessages: true,
            hasSavedReactionTags: batch.HasReactionTags);

        await commandBus.PublishAsync(command);
        return null!;
    }
}
