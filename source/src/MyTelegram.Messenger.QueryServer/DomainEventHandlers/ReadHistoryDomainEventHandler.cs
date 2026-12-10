using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Interfaces;

namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

public class ReadHistoryDomainEventHandler(
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IAckCacheService ackCacheService,
    IPeerHelper peerHelper,
    IPtsHelper ptsHelper,
    IChannelAppService channelAppService,
    IReadHistoryConverterService readHistoryConverterService)
    : DomainEventHandlerBase(objectMessageSender,
            commandBus,
            idGenerator,
            ackCacheService),
        ISubscribeSynchronousTo<DialogAggregate, DialogId, UpdateReadChannelInboxEvent>,
        ISubscribeSynchronousTo<DialogAggregate, DialogId, UpdateReadChannelOutboxEvent>,
        ISubscribeSynchronousTo<DialogAggregate, DialogId, ReadChannelInboxMessageEvent>,
        ISubscribeSynchronousTo<ReadHistorySaga, ReadHistorySagaId, ReadHistoryCompletedSagaEvent>,
        ISubscribeSynchronousTo<ReadChannelHistorySaga, ReadChannelHistorySagaId, ReadChannelHistoryCompletedSagaEvent>,
        ISubscribeSynchronousTo<ReadHistorySaga, ReadHistorySagaId, UpdateInboxMaxIdCompletedSagaEvent>,
        ISubscribeSynchronousTo<ReadHistorySaga, ReadHistorySagaId, UpdateOutboxMaxIdCompletedSagaEvent>
{
    public async Task HandleAsync(
        IDomainEvent<DialogAggregate, DialogId, UpdateReadChannelInboxEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var aggregateEvent = domainEvent.AggregateEvent;
        var requestInfo = aggregateEvent.RequestInfo;
        if (aggregateEvent.AlreadyRead)
        {
            await SendRpcMessageToClientAsync(requestInfo, new TBoolFalse(), requestInfo.UserId);
            return;
        }

        await SendRpcMessageToClientAsync(requestInfo, new TBoolTrue(), requestInfo.UserId);

        var channelReadModel = await channelAppService.GetAsync((long?)aggregateEvent.ChannelId);
        var updates = new TUpdateShort
        {
            Update = new TUpdateReadChannelInbox
            {
                ChannelId = aggregateEvent.ChannelId,
                MaxId = aggregateEvent.MaxId,
                Pts = channelReadModel?.Pts ?? 0,
                StillUnreadCount = Math.Max(0, (channelReadModel?.TopMessageId ?? 0) - aggregateEvent.MaxId)
            },
            Date = DateTime.UtcNow.ToTimestamp()
        };

        await PushUpdatesToPeerAsync(
            requestInfo.UserId.ToUserPeer(),
            updates,
            excludeAuthKeyId: requestInfo.PermAuthKeyId);
    }

    public async Task HandleAsync(
        IDomainEvent<DialogAggregate, DialogId, UpdateReadChannelOutboxEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var aggregateEvent = domainEvent.AggregateEvent;
        var updates = new TUpdateShort
        {
            Update = new TUpdateReadChannelOutbox
            {
                ChannelId = aggregateEvent.ChannelId,
                MaxId = aggregateEvent.MaxId
            },
            Date = DateTime.UtcNow.ToTimestamp()
        };

        await PushUpdatesToPeerAsync(aggregateEvent.MessageSenderUserId.ToUserPeer(), updates);
    }

    public async Task HandleAsync(
        IDomainEvent<DialogAggregate, DialogId, ReadChannelInboxMessageEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var aggregateEvent = domainEvent.AggregateEvent;
        var requestInfo = aggregateEvent.RequestInfo;
        await SendRpcMessageToClientAsync(requestInfo, new TBoolTrue(), requestInfo.UserId);

        var channelReadModel = await channelAppService.GetAsync((long?)aggregateEvent.ChannelId);
        var updates = new TUpdateShort
        {
            Update = new TUpdateReadChannelInbox
            {
                ChannelId = aggregateEvent.ChannelId,
                MaxId = aggregateEvent.MaxId,
                Pts = channelReadModel?.Pts ?? 0,
                StillUnreadCount = Math.Max(0, (channelReadModel?.TopMessageId ?? 0) - aggregateEvent.MaxId)
            },
            Date = DateTime.UtcNow.ToTimestamp()
        };

        await PushUpdatesToPeerAsync(
            requestInfo.UserId.ToUserPeer(),
            updates,
            excludeAuthKeyId: requestInfo.PermAuthKeyId);
    }

    public async Task HandleAsync(
        IDomainEvent<ReadChannelHistorySaga, ReadChannelHistorySagaId, ReadChannelHistoryCompletedSagaEvent>
            domainEvent,
        CancellationToken cancellationToken)
    {
        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo,
            new TBoolTrue(),
            domainEvent.AggregateEvent.RequestInfo.UserId);

        var updates = new TUpdateShort
        {
            Update = new TUpdateReadChannelOutbox
            {
                ChannelId = domainEvent.AggregateEvent.ChannelId,
                MaxId = domainEvent.AggregateEvent.MessageId
            },
            Date = DateTime.UtcNow.ToTimestamp()
        };

        await PushUpdatesToPeerAsync(domainEvent.AggregateEvent.SenderPeerId.ToUserPeer(), updates);
    }

    public async Task HandleAsync(
        IDomainEvent<ReadHistorySaga, ReadHistorySagaId, ReadHistoryCompletedSagaEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var affectedMessages = new TAffectedMessages { Pts = domainEvent.AggregateEvent.ReaderPts, PtsCount = 1 };

        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo,
                affectedMessages,
                domainEvent.AggregateEvent.ReaderUserId);
        var peer = domainEvent.AggregateEvent.ReaderToPeer;
        var updateReadHistoryInbox = new TUpdateReadHistoryInbox
        {
            Peer = peer.ToPeer(),
            MaxId = domainEvent.AggregateEvent.ReaderMessageId,
            Pts = domainEvent.AggregateEvent.ReaderPts,
            PtsCount = 1
        };
        var selfOtherDevicesUpdates = new TUpdates
        {
            Updates = new TVector<IUpdate>(updateReadHistoryInbox),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp()
        };
        await PushUpdatesToPeerAsync(new Peer(PeerType.User, domainEvent.AggregateEvent.ReaderUserId),
            selfOtherDevicesUpdates,
            domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId,
            pts: domainEvent.AggregateEvent.ReaderPts);

        if (!domainEvent.AggregateEvent.IsOut && !domainEvent.AggregateEvent.OutboxAlreadyRead &&
            !peerHelper.IsBotUser(domainEvent.AggregateEvent.SenderPeerId))
        {
            var readHistoryUpdates = readHistoryConverterService.ToReadHistoryUpdates(domainEvent.AggregateEvent);

            var toPeer = new Peer(PeerType.User, domainEvent.AggregateEvent.SenderPeerId);
            await PushUpdatesToPeerAsync(
                toPeer,
                readHistoryUpdates,
                excludeAuthKeyId: null,
                pts: domainEvent.AggregateEvent.SenderPts);
        }
    }

    public async Task HandleAsync(
        IDomainEvent<ReadHistorySaga, ReadHistorySagaId, UpdateInboxMaxIdCompletedSagaEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var aggregateEvent = domainEvent.AggregateEvent;
        var ownerUserId = aggregateEvent.OwnerUserId ?? aggregateEvent.RequestInfo.UserId;
        if (aggregateEvent.AlreadyRead)
        {
            var currentPts = (await ptsHelper.GetPtsForUserAsync(ownerUserId)).Pts;
            await SendRpcMessageToClientAsync(aggregateEvent.RequestInfo,
                new TAffectedMessages { Pts = currentPts, PtsCount = 0 },
                ownerUserId);
            return;
        }

        var affectedMessages = new TAffectedMessages { Pts = aggregateEvent.Pts, PtsCount = 1 };

        await SendRpcMessageToClientAsync(aggregateEvent.RequestInfo,
                affectedMessages,
                ownerUserId);

        var partnerPeerId = aggregateEvent.ToPeerId ?? ownerUserId;
        var updateReadHistoryInbox = new TUpdateReadHistoryInbox
        {
            Peer = partnerPeerId.ToUserPeer().ToPeer(),
            MaxId = aggregateEvent.MaxId,
            Pts = aggregateEvent.Pts,
            PtsCount = 1
        };
        var selfOtherDevicesUpdates = new TUpdates
        {
            Updates = new TVector<IUpdate>(updateReadHistoryInbox),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp()
        };
        await PushUpdatesToPeerAsync(ownerUserId.ToUserPeer(),
            selfOtherDevicesUpdates,
            ownerUserId == aggregateEvent.RequestInfo.UserId
                ? aggregateEvent.RequestInfo.PermAuthKeyId
                : null,
            pts: aggregateEvent.Pts);
    }

    public async Task HandleAsync(
        IDomainEvent<ReadHistorySaga, ReadHistorySagaId, UpdateOutboxMaxIdCompletedSagaEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var readHistoryUpdates =
            readHistoryConverterService.ToReadHistoryUpdates(domainEvent.AggregateEvent);

        var toPeer = new Peer(PeerType.User, domainEvent.AggregateEvent.UserId);
        await PushUpdatesToPeerAsync(
            toPeer,
            readHistoryUpdates,
            pts: domainEvent.AggregateEvent.Pts);
    }
}
