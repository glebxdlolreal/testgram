using MyTelegram.Messenger.Services.Interfaces;

namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

public class DeleteMessagesEventHandler(
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IAckCacheService ackCacheService,
    IUpdatesConverterService updatesConverterService,
    IQueryProcessor queryProcessor,
    ISavedDialogAppService savedDialogAppService,
    MyTelegram.Messenger.Services.Caching.IPtsHelper ptsHelper)
    : DomainEventHandlerBase(objectMessageSender, commandBus, idGenerator, ackCacheService),
        ISubscribeSynchronousTo<DeleteMessagesSaga4, DeleteMessagesSaga4Id, DeleteSelfMessagesCompletedSagaEvent>,
        ISubscribeSynchronousTo<DeleteMessagesSaga4, DeleteMessagesSaga4Id,
            DeleteOtherParticipantMessagesCompletedSagaEvent>,
        ISubscribeSynchronousTo<DeleteMessagesSaga4, DeleteMessagesSaga4Id, DeleteSelfHistoryCompletedSagaEvent>,
        ISubscribeSynchronousTo<DeleteMessagesSaga4, DeleteMessagesSaga4Id,
            DeleteOtherParticipantHistoryCompletedSagaEvent>,
        ISubscribeSynchronousTo<DeleteChannelMessagesSaga, DeleteChannelMessagesSagaId,
            DeleteChannelMessagesCompletedSagaEvent>,
        ISubscribeSynchronousTo<DeleteChannelMessagesSaga, DeleteChannelMessagesSagaId,
            DeleteChannelHistoryCompletedSagaEvent>,
        ISubscribeSynchronousTo<DeleteChannelMessagesSaga, DeleteChannelMessagesSagaId,
            DeleteChannelMessagesAlreadyDeletedSagaEvent>,
        ISubscribeSynchronousTo<DeleteReplyMessagesSaga, DeleteReplyMessagesSagaId,
            DeleteReplyMessagesCompletedSagaEvent>,
        ISubscribeSynchronousTo<DialogAggregate, DialogId, ChannelHistoryClearedEvent>
{
    public async Task HandleAsync(
        IDomainEvent<DeleteChannelMessagesSaga, DeleteChannelMessagesSagaId, DeleteChannelMessagesAlreadyDeletedSagaEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        // A retry acknowledges the current channel state, without recording another deletion or push.
        var current = await queryProcessor.ProcessAsync(
            new GetPtsByPeerIdQuery(domainEvent.AggregateEvent.ChannelId), cancellationToken);
        var pts = current?.Pts ?? MyTelegramConsts.PtsInitId;
        IObject result = domainEvent.AggregateEvent.IsDeleteHistoryForEveryone
            ? new TUpdates
            {
                Updates = [],
                Users = [],
                Chats = [],
                Date = DateTime.UtcNow.ToTimestamp()
            }
            : domainEvent.AggregateEvent.IsDeleteHistory
                ? new TAffectedHistory { Pts = pts, PtsCount = 0, Offset = 0 }
                : new TAffectedMessages { Pts = pts, PtsCount = 0 };
        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, result);
    }

    public async Task HandleAsync(
        IDomainEvent<DeleteChannelMessagesSaga, DeleteChannelMessagesSagaId, DeleteChannelHistoryCompletedSagaEvent>
            domainEvent, CancellationToken cancellationToken)
    {
        var nextMaxId = !domainEvent.AggregateEvent.IsLastBatch && domainEvent.AggregateEvent.MessageIds.Count > 0
            ? domainEvent.AggregateEvent.MessageIds.Min()
            : 0;
        var date = DateTime.UtcNow.ToTimestamp();
        var deletedBoxItem = new DeletedBoxItem(domainEvent.AggregateEvent.ChannelId,
            domainEvent.AggregateEvent.Pts,
            domainEvent.AggregateEvent.PtsCount,
            domainEvent.AggregateEvent.MessageIds);
        var updates = updatesConverterService
            .ToDeleteMessagesUpdates(PeerType.Channel,
                deletedBoxItem,
                date);
        // channels.deleteHistory returns IUpdates, while channels.deleteParticipantHistory returns IAffectedHistory.
        IObject r = domainEvent.AggregateEvent.IsDeleteHistoryForEveryone
            ? updates
            : new TAffectedHistory
            {
                Pts = domainEvent.AggregateEvent.Pts,
                PtsCount = domainEvent.AggregateEvent.PtsCount,
                Offset = nextMaxId
            };
        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, r,
            domainEvent.AggregateEvent.RequestInfo.UserId,
            domainEvent.AggregateEvent.Pts,
            PeerType.Channel);
        await PushUpdatesToPeerAsync(
            new Peer(PeerType.Channel, domainEvent.AggregateEvent.ChannelId),
            updates,
            excludeAuthKeyId: domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId,
            pts: domainEvent.AggregateEvent.Pts
        );
    }

    public async Task HandleAsync(
        IDomainEvent<DeleteChannelMessagesSaga, DeleteChannelMessagesSagaId, DeleteChannelMessagesCompletedSagaEvent>
            domainEvent, CancellationToken cancellationToken)
    {
        var channelId = domainEvent.AggregateEvent.ChannelId;
        var updates = updatesConverterService.ToDeleteMessagesUpdates(PeerType.Channel,
            new DeletedBoxItem(channelId, domainEvent.AggregateEvent.Pts,
                domainEvent.AggregateEvent.PtsCount, domainEvent.AggregateEvent.MessageIds),
            DateTime.UtcNow.ToTimestamp());

        var globalSeqNo = await SavePushUpdatesAsync(channelId, updates, domainEvent.AggregateEvent.Pts,
            excludeAuthKeyId: null, excludeUserId: null, chats: new List<long> { channelId });
        await UpdateSelfGlobalSeqNoAfterSendChannelMessageAsync(
            domainEvent.AggregateEvent.RequestInfo.UserId,
            globalSeqNo,
            domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId);
        await AddRpcGlobalSeqNoForAuthKeyIdAsync(domainEvent.AggregateEvent.RequestInfo.ReqMsgId,
            domainEvent.AggregateEvent.RequestInfo.UserId, globalSeqNo);

        var r = new TAffectedMessages
        {
            Pts = domainEvent.AggregateEvent.Pts,
            PtsCount = domainEvent.AggregateEvent.PtsCount
        };

        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, r,
            domainEvent.AggregateEvent.RequestInfo.UserId,
            domainEvent.AggregateEvent.Pts,
            PeerType.Channel
        );

        await PushUpdatesToChannelMemberAsync(domainEvent.AggregateEvent.RequestInfo.UserId.ToUserPeer(),
            channelId.ToChannelPeer(),
            updates,
            domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId,
            skipSaveUpdates: true
        );
    }

    public Task HandleAsync(
        IDomainEvent<DeleteMessagesSaga4, DeleteMessagesSaga4Id, DeleteOtherParticipantHistoryCompletedSagaEvent>
            domainEvent, CancellationToken cancellationToken)
    {
        var updates = updatesConverterService.ToDeleteMessagesUpdates(PeerType.User,
            new DeletedBoxItem(domainEvent.AggregateEvent.UserId, domainEvent.AggregateEvent.Pts,
                domainEvent.AggregateEvent.PtsCount, domainEvent.AggregateEvent.MessageIds),
            DateTime.UtcNow.ToTimestamp());
        //var layeredUpdates = layeredUpdatesService.GetLayeredData(c => c.ToDeleteMessagesUpdates(PeerType.User,
        //    new DeletedBoxItem(domainEvent.AggregateEvent.UserId, domainEvent.AggregateEvent.Pts,
        //        domainEvent.AggregateEvent.PtsCount, domainEvent.AggregateEvent.MessageIds),
        //    DateTime.UtcNow.ToTimestamp()));

        return PushUpdatesToPeerAsync(domainEvent.AggregateEvent.UserId.ToUserPeer(), updates,
            pts: domainEvent.AggregateEvent.Pts /*, layeredData: layeredUpdates*/);
    }

    public Task HandleAsync(
        IDomainEvent<DeleteMessagesSaga4, DeleteMessagesSaga4Id, DeleteOtherParticipantMessagesCompletedSagaEvent>
            domainEvent, CancellationToken cancellationToken)
    {
        var updates = updatesConverterService.ToDeleteMessagesUpdates(PeerType.User,
            new DeletedBoxItem(domainEvent.AggregateEvent.UserId, domainEvent.AggregateEvent.Pts,
                domainEvent.AggregateEvent.PtsCount, domainEvent.AggregateEvent.MessageIds),
            DateTime.UtcNow.ToTimestamp());
        //var layeredUpdates = layeredUpdatesService.GetLayeredData(c => c.ToDeleteMessagesUpdates(PeerType.User,
        //    new DeletedBoxItem(domainEvent.AggregateEvent.UserId, domainEvent.AggregateEvent.Pts,
        //        domainEvent.AggregateEvent.PtsCount, domainEvent.AggregateEvent.MessageIds),
        //    DateTime.UtcNow.ToTimestamp()));

        return PushUpdatesToPeerAsync(domainEvent.AggregateEvent.UserId.ToUserPeer(), updates,
            pts: domainEvent.AggregateEvent.Pts);
    }

    public async Task HandleAsync(
        IDomainEvent<DeleteMessagesSaga4, DeleteMessagesSaga4Id, DeleteSelfHistoryCompletedSagaEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        if (domainEvent.AggregateEvent.PtsCount == 0)
        {
            var completed = domainEvent.AggregateEvent;
            var userId = completed.RequestInfo.UserId;
            var pts = (await ptsHelper.GetPtsForUserAsync(userId))?.Pts ?? ptsHelper.GetCachedPts(userId);
            await SendRpcMessageToClientAsync(completed.RequestInfo,
                new TAffectedHistory { Pts = pts, PtsCount = 0, Offset = completed.Offset }, userId, pts);
            return;
        }

        IObject r = new TAffectedHistory
        {
            Pts = domainEvent.AggregateEvent.Pts,
            PtsCount = domainEvent.AggregateEvent.PtsCount,
            Offset = domainEvent.AggregateEvent.Offset
        };
        if (domainEvent.AggregateEvent.IsDeletePhoneCallHistory)
        {
            r = new TAffectedFoundMessages
            {
                Pts = domainEvent.AggregateEvent.Pts,
                PtsCount = domainEvent.AggregateEvent.PtsCount,
                Offset = domainEvent.AggregateEvent.Offset,
                Messages = new TVector<int>(domainEvent.AggregateEvent.MessageIds)
            };
        }

        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, r,
            domainEvent.AggregateEvent.RequestInfo.UserId, domainEvent.AggregateEvent.Pts);
        var selfOtherDeviceUpdates = updatesConverterService.ToDeleteMessagesUpdates(PeerType.User,
            new DeletedBoxItem(domainEvent.AggregateEvent.RequestInfo.UserId, domainEvent.AggregateEvent.Pts,
                domainEvent.AggregateEvent.PtsCount, domainEvent.AggregateEvent.MessageIds),
            DateTime.UtcNow.ToTimestamp());

        await PushUpdatesToPeerAsync(domainEvent.AggregateEvent.RequestInfo.UserId.ToUserPeer(), selfOtherDeviceUpdates,
            domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId, pts: domainEvent.AggregateEvent.Pts);

        if (domainEvent.AggregateEvent.IsSavedMessages)
        {
            await HandleSavedMessagesDeletedSideEffectsAsync(
                domainEvent.AggregateEvent.RequestInfo.UserId,
                domainEvent.AggregateEvent.HasSavedReactionTags);
        }
    }

    public async Task HandleAsync(
        IDomainEvent<DeleteMessagesSaga4, DeleteMessagesSaga4Id, DeleteSelfMessagesCompletedSagaEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var completed = domainEvent.AggregateEvent;
        IObject r = completed.RequestInfo.TopicHistoryOffset is { } offset
            ? new TAffectedHistory { Pts = completed.Pts, PtsCount = completed.PtsCount, Offset = offset }
            : new TAffectedMessages { Pts = completed.Pts, PtsCount = completed.PtsCount };
        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo,
            r,
            domainEvent.AggregateEvent.RequestInfo.UserId, domainEvent.AggregateEvent.Pts);

        var selfOtherDeviceUpdates = updatesConverterService.ToDeleteMessagesUpdates(PeerType.User,
            new DeletedBoxItem(domainEvent.AggregateEvent.RequestInfo.UserId, domainEvent.AggregateEvent.Pts,
                domainEvent.AggregateEvent.PtsCount, domainEvent.AggregateEvent.MessageIds),
            DateTime.UtcNow.ToTimestamp());
        await PushUpdatesToPeerAsync(domainEvent.AggregateEvent.RequestInfo.UserId.ToUserPeer(), selfOtherDeviceUpdates,
            domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId, pts: domainEvent.AggregateEvent.Pts);

        if (domainEvent.AggregateEvent.IsSavedMessages)
        {
            await HandleSavedMessagesDeletedSideEffectsAsync(
                domainEvent.AggregateEvent.RequestInfo.UserId,
                domainEvent.AggregateEvent.HasSavedReactionTags);
        }
    }

    private async Task HandleSavedMessagesDeletedSideEffectsAsync(long userId, bool hasSavedReactionTags)
    {
        var now = DateTime.UtcNow.ToTimestamp();
        var unpinnedPeers = await savedDialogAppService.PruneEmptyPinnedPeersAsync(userId);
        foreach (var peer in unpinnedPeers)
        {
            var unpinUpdate = new TUpdateShort
            {
                Update = new TUpdateSavedDialogPinned
                {
                    Pinned = false,
                    Peer = new TDialogPeer { Peer = peer.ToPeer() }
                },
                Date = now
            };
            await PushMessageToPeerAsync(userId.ToUserPeer(), unpinUpdate);
        }

        if (hasSavedReactionTags)
        {
            var tagUpdate = new TUpdateShort
            {
                Update = new TUpdateSavedReactionTags(),
                Date = now
            };
            await PushMessageToPeerAsync(userId.ToUserPeer(), tagUpdate);
        }
    }

    public Task HandleAsync(
        IDomainEvent<DeleteReplyMessagesSaga, DeleteReplyMessagesSagaId, DeleteReplyMessagesCompletedSagaEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        if (domainEvent.AggregateEvent.PtsCount == 0)
        {
            return Task.CompletedTask;
        }

        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateDeleteChannelMessages
            {
                ChannelId = domainEvent.AggregateEvent.ChannelId,
                Messages = new TVector<int>(domainEvent.AggregateEvent.MessageIds),
                Pts = domainEvent.AggregateEvent.Pts,
                PtsCount = domainEvent.AggregateEvent.PtsCount
            }),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp()
        };

        return PushUpdatesToPeerAsync(
            domainEvent.AggregateEvent.ChannelId.ToChannelPeer(),
            updates,
            pts: domainEvent.AggregateEvent.Pts);
    }

    public async Task HandleAsync(IDomainEvent<DialogAggregate, DialogId, ChannelHistoryClearedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var updateChannelAvailableMessages = new TUpdateChannelAvailableMessages
        {
            ChannelId = domainEvent.AggregateEvent.ChannelId,
            AvailableMinId = domainEvent.AggregateEvent.HistoryMinId
        };
        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(updateChannelAvailableMessages),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp(),
            Seq = 0
        };
        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, updates);

        await PushMessageToPeerAsync(domainEvent.AggregateEvent.RequestInfo.UserId.ToUserPeer(), updates,
            domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId);
    }
}