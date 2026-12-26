using EventFlow;
using EventFlow.Aggregates.ExecutionResults;
using EventFlow.Commands;
using EventFlow.Core;
using EventFlow.EventStores;
using MyTelegram.Domain.Aggregates.Channel;
using MyTelegram.Domain.Aggregates.Dialog;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Domain.Aggregates.Temp;
using MyTelegram.Domain.Sagas;
using MyTelegram.Domain.Sagas.Events;
using MyTelegram.Domain.Sagas.Identities;
using MyTelegram.Schema;

namespace MyTelegram.Domain.Tests.UnitTests.Sagas;

public sealed class BatchPtsSagaTests
{
    private static IDomainEvent<TAggregate, TIdentity, TEvent> WrapEvent<TAggregate, TIdentity, TEvent>(
        TEvent ev, TIdentity id, int seq = 1)
        where TAggregate : IAggregateRoot<TIdentity>
        where TIdentity : IIdentity
        where TEvent : IAggregateEvent<TAggregate, TIdentity>
    {
        return new DomainEvent<TAggregate, TIdentity, TEvent>(
            ev,
            new Metadata(),
            DateTimeOffset.UtcNow,
            id,
            seq);
    }

    private static RequestInfo MakeReq(long userId = 1001) =>
        RequestInfo.Empty with { UserId = userId, AuthKeyId = 500, PermAuthKeyId = 500, RequestId = Guid.NewGuid(), Date = 1700000000 };

    [Fact]
    public async Task CreateChannelSaga_DoesNotBurnPhantomPtsOnChannelCreation()
    {
        var ids = new Mock<IIdGenerator>();
        ids.Setup(x => x.NextIdAsync(It.IsAny<IdType>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        var inviteHelper = new Mock<IChatInviteLinkHelper>();
        inviteHelper.Setup(x => x.GenerateInviteLink()).Returns("invite-link");

        var saga = new CreateChannelSaga(
            new CreateChannelSagaId("createchannelsaga-" + Guid.NewGuid()),
            Mock.Of<IEventStore>(),
            ids.Object,
            inviteHelper.Object);

        const long channelId = MyTelegramConsts.ChannelInitId + 50;
        var ev = new ChannelCreatedEvent(
            MakeReq(1001),
            channelId,
            1001,
            broadcast: true,
            megaGroup: false,
            title: "Test Channel",
            about: null,
            geoPoint: null,
            address: null,
            accessHash: 123456L,
            date: 1700000000,
            randomId: 999L,
            messageAction: new TMessageActionChannelCreate { Title = "Test Channel" },
            ttlPeriod: null,
            migratedFromChat: false,
            migratedFromChatId: null,
            migratedMaxId: null,
            photoId: null,
            autoCreateFromChat: false,
            ttlFromDefaultSetting: false,
            memberUserIds: [],
            botUserIds: [],
            forum: false,
            forumTabs: false,
            missingInviteeUserIds: []);

        await saga.HandleAsync(
            WrapEvent<ChannelAggregate, ChannelId, ChannelCreatedEvent>(ev, ChannelId.Create(channelId)),
            Mock.Of<ISagaContext>(),
            CancellationToken.None);

        ids.Verify(
            x => x.NextIdAsync(IdType.Pts, It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task SendMessageSaga_SkipsPtsAllocationForScheduledMessages()
    {
        var ids = new Mock<IIdGenerator>();
        ids.Setup(x => x.NextIdAsync(IdType.ScheduleMessageId, 1001, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(500);
        ids.Setup(x => x.NextIdAsync(IdType.Pts, It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(999);

        var saga = new SendMessageSaga(
            new SendMessageSagaId("sendmessagesaga-" + Guid.NewGuid()),
            Mock.Of<IEventStore>(),
            ids.Object);

        var scheduledMsg = new MessageItem(
            OwnerPeer: new Peer(PeerType.User, 1001),
            ToPeer: new Peer(PeerType.User, 1002),
            SenderPeer: new Peer(PeerType.User, 1001),
            SenderUserId: 1001,
            MessageId: 0,
            Message: "scheduled hello",
            Date: 1700000000,
            RandomId: 12345L,
            IsOut: true,
            ScheduleDate: 1700003600);

        var started = new SendMessageStartedEvent(
            MakeReq(1001),
            [new SendMessageItem(scheduledMsg)],
            clearDraft: false,
            isSendQuickReplyMessages: false,
            isSendGroupedMessages: false);

        await saga.HandleAsync(
            WrapEvent<TempAggregate, TempId, SendMessageStartedEvent>(started, TempId.New),
            Mock.Of<ISagaContext>(),
            CancellationToken.None);

        ids.Verify(x => x.NextIdAsync(IdType.ScheduleMessageId, 1001, 1, It.IsAny<CancellationToken>()), Times.Once);
        ids.Verify(x => x.NextIdAsync(IdType.Pts, It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeleteChannelMessagesSaga_AllocatesSingleContiguousBatchPtsForMultipleDeletes()
    {
        var ids = new Mock<IIdGenerator>();
        ids.Setup(x => x.NextIdAsync(IdType.Pts, 100, 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync(53);

        var saga = new DeleteChannelMessagesSaga(
            new DeleteChannelMessagesSagaId("deletechannelmessagessaga-" + Guid.NewGuid()),
            Mock.Of<IEventStore>(),
            ids.Object);

        saga.ApplyEvents([
            WrapEvent<DeleteChannelMessagesSaga, DeleteChannelMessagesSagaId, DeleteChannelMessagesSagaStartedSagaEvent>(
                new DeleteChannelMessagesSagaStartedSagaEvent(MakeReq(1001), 100, [10, 11, 12], 0, null, false, null, null, null),
                saga.Id, 1)
        ]);

        foreach (var msgId in new[] { 10, 11, 12 })
        {
            await saga.HandleAsync(
                WrapEvent<MessageAggregate, MessageId, ChannelMessageDeletedEvent>(
                    new ChannelMessageDeletedEvent(MakeReq(1001), 100, msgId, false, null, null, null),
                    MessageId.Create(100, msgId)),
                Mock.Of<ISagaContext>(),
                CancellationToken.None);
        }

        // Must allocate ONE contiguous batch of step=3, never 3 separate step=1 calls.
        ids.Verify(x => x.NextIdAsync(IdType.Pts, 100, 3, It.IsAny<CancellationToken>()), Times.Once);
        ids.Verify(x => x.NextIdAsync(IdType.Pts, 100, 1, It.IsAny<CancellationToken>()), Times.Never);

        var completed = saga.UncommittedEvents
            .Select(e => e.AggregateEvent)
            .OfType<DeleteChannelMessagesCompletedSagaEvent>()
            .Single();
        completed.Pts.ShouldBe(53);
        completed.PtsCount.ShouldBe(3);
        completed.MessageIds.ShouldBe([10, 11, 12]);
    }

    [Fact]
    public async Task DeleteMessagesSaga4_AllocatesSingleContiguousBatchPtsPerOwner()
    {
        var ids = new Mock<IIdGenerator>();
        ids.Setup(x => x.NextIdAsync(IdType.Pts, 1001, 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync(23);

        var saga = new DeleteMessagesSaga4(
            new DeleteMessagesSaga4Id("deletemessagessaga4-" + Guid.NewGuid()),
            Mock.Of<IEventStore>(),
            ids.Object);

        var items = new List<MessageItemToBeDeleted>
        {
            new(1001, 1, PeerType.User, 1002),
            new(1001, 2, PeerType.User, 1002),
            new(1001, 3, PeerType.User, 1002)
        };

        await saga.HandleAsync(
            WrapEvent<TempAggregate, TempId, DeleteMessagesStartedEvent>(
                new DeleteMessagesStartedEvent(MakeReq(1001), items, false, false, null, null, false, false),
                TempId.New),
            Mock.Of<ISagaContext>(),
            CancellationToken.None);

        foreach (var item in items)
        {
            await saga.HandleAsync(
                WrapEvent<MessageAggregate, MessageId, MessageDeleted4Event>(
                    new MessageDeleted4Event(MakeReq(1001), new Peer(PeerType.User, 1002), 1001, item.MessageId, true, 1001, item.MessageId),
                    MessageId.Create(1001, item.MessageId)),
                Mock.Of<ISagaContext>(),
                CancellationToken.None);
        }

        ids.Verify(x => x.NextIdAsync(IdType.Pts, 1001, 3, It.IsAny<CancellationToken>()), Times.Once);
        ids.Verify(x => x.NextIdAsync(IdType.Pts, 1001, 1, It.IsAny<CancellationToken>()), Times.Never);

        var completed = saga.UncommittedEvents
            .Select(e => e.AggregateEvent)
            .OfType<DeleteSelfMessagesCompletedSagaEvent>()
            .Single();
        completed.Pts.ShouldBe(23);
        completed.PtsCount.ShouldBe(3);
    }

    [Fact]
    public async Task DeleteHistory_OnlyPeerCopiesRemain_AcknowledgesCallerAndUpdatesPeer()
    {
        var ids = new Mock<IIdGenerator>(MockBehavior.Strict);
        ids.Setup(x => x.NextIdAsync(IdType.Pts, 1002, 1, It.IsAny<CancellationToken>())).ReturnsAsync(42);
        var saga = new DeleteMessagesSaga4(new DeleteMessagesSaga4Id("deletemessagessaga4-" + Guid.NewGuid()),
            Mock.Of<IEventStore>(), ids.Object);
        var request = MakeReq(1001);
        var item = new MessageItemToBeDeleted(1002, 77, PeerType.User, 1001);
        await saga.HandleAsync(WrapEvent<TempAggregate, TempId, DeleteHistoryStartedEvent>(
            new DeleteHistoryStartedEvent(request, [item], true, true, false, 0, true, false, false, 0,
                removeEmptyDialog: true), TempId.New),
            Mock.Of<ISagaContext>(), CancellationToken.None);
        await saga.HandleAsync(WrapEvent<MessageAggregate, MessageId, MessageDeleted4Event>(
            new MessageDeleted4Event(request, new Peer(PeerType.User, 1001), 1002, 77, false, 1001, 12),
            MessageId.Create(1002, 77)), Mock.Of<ISagaContext>(), CancellationToken.None);

        saga.SagaState.ToPeer.PeerId.ShouldBe(1002);
        var events = saga.UncommittedEvents.Select(e => e.AggregateEvent).ToList();
        var reply = events.OfType<DeleteSelfHistoryCompletedSagaEvent>().Single();
        reply.PtsCount.ShouldBe(0);
        reply.Offset.ShouldBe(0);
        var update = events.OfType<DeleteOtherParticipantHistoryCompletedSagaEvent>().Single();
        update.UserId.ShouldBe(1002);
        update.MessageIds.Single().ShouldBe(77);
        update.Pts.ShouldBe(42);
    }

    [Fact]
    public async Task UnpinAllMessagesSaga_AllocatesSingleContiguousBatchPts()
    {
        var ids = new Mock<IIdGenerator>();
        ids.Setup(x => x.NextIdAsync(IdType.Pts, 1001, 2, It.IsAny<CancellationToken>()))
            .ReturnsAsync(32);

        var saga = new UnpinAllMessagesSaga(
            new UnpinAllMessagesSagaId("unpinallmessagessaga-" + Guid.NewGuid()),
            Mock.Of<IEventStore>(),
            ids.Object);

        var req = MakeReq(1001);
        var toPeer = new Peer(PeerType.User, 1002);
        var items = new List<SimpleMessageItem>
        {
            new(1001, 10, PeerType.User, 1002),
            new(1001, 11, PeerType.User, 1002)
        };

        await saga.HandleAsync(
            WrapEvent<TempAggregate, TempId, UnpinAllMessagesStartedEvent>(
                new UnpinAllMessagesStartedEvent(req, items, toPeer, lastBatch: true),
                TempId.New),
            Mock.Of<ISagaContext>(),
            CancellationToken.None);

        foreach (var item in items)
        {
            await saga.HandleAsync(
                WrapEvent<MessageAggregate, MessageId, MessageUnpinnedEvent>(
                    new MessageUnpinnedEvent(req, 1001, item.MessageId),
                    MessageId.Create(1001, item.MessageId)),
                Mock.Of<ISagaContext>(),
                CancellationToken.None);
        }

        ids.Verify(x => x.NextIdAsync(IdType.Pts, 1001, 2, It.IsAny<CancellationToken>()), Times.Once);
        ids.Verify(x => x.NextIdAsync(IdType.Pts, 1001, 1, It.IsAny<CancellationToken>()), Times.Never);

        var completed = saga.UncommittedEvents
            .Select(e => e.AggregateEvent)
            .OfType<UnpinAllMessagesCompletedSagaEvent>()
            .Single();
        completed.Pts.ShouldBe(32);
        completed.PtsCount.ShouldBe(2);
        completed.Offset.ShouldBe(0);
    }

    [Fact]
    public async Task EditPeerFoldersSaga_AllocatesSingleContiguousBatchPts()
    {
        var ids = new Mock<IIdGenerator>();
        ids.Setup(x => x.NextIdAsync(IdType.Pts, 1001, 2, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);

        var saga = new EditPeerFoldersSaga(
            new EditPeerFoldersSagaId("editpeerfolderssaga-" + Guid.NewGuid()),
            Mock.Of<IEventStore>(),
            ids.Object);

        var req = MakeReq(1001);
        var folderPeers = new List<IInputFolderPeer>
        {
            new TInputFolderPeer { Peer = new TInputPeerUser { UserId = 2001 }, FolderId = 1 },
            new TInputFolderPeer { Peer = new TInputPeerUser { UserId = 2002 }, FolderId = 1 }
        };

        await saga.HandleAsync(
            WrapEvent<TempAggregate, TempId, EditPeerFoldersStartedEvent>(
                new EditPeerFoldersStartedEvent(req, folderPeers),
                TempId.New),
            Mock.Of<ISagaContext>(),
            CancellationToken.None);

        await saga.HandleAsync(
            WrapEvent<DialogAggregate, DialogId, DialogFolderUpdatedEvent>(
                new DialogFolderUpdatedEvent(req, 1001, new Peer(PeerType.User, 2001), 1),
                DialogId.Create(1001, PeerType.User, 2001)),
            Mock.Of<ISagaContext>(),
            CancellationToken.None);

        await saga.HandleAsync(
            WrapEvent<DialogAggregate, DialogId, DialogFolderUpdatedEvent>(
                new DialogFolderUpdatedEvent(req, 1001, new Peer(PeerType.User, 2002), 1),
                DialogId.Create(1001, PeerType.User, 2002)),
            Mock.Of<ISagaContext>(),
            CancellationToken.None);

        ids.Verify(x => x.NextIdAsync(IdType.Pts, 1001, 2, It.IsAny<CancellationToken>()), Times.Once);
        ids.Verify(x => x.NextIdAsync(IdType.Pts, 1001, 1, It.IsAny<CancellationToken>()), Times.Never);

        var completed = saga.UncommittedEvents
            .Select(e => e.AggregateEvent)
            .OfType<EditPeerFoldersCompletedSagaEvent>()
            .Single();
        completed.Pts.ShouldBe(42);
        completed.PtsCount.ShouldBe(2);
    }

    [Fact]
    public async Task UpdateMessagePinnedSaga_UsesOwnerPeerUserForLegacyGroupServiceMessage()
    {
        var ids = new Mock<IIdGenerator>();
        ids.Setup(x => x.NextIdAsync(IdType.Pts, 1001, 1, It.IsAny<CancellationToken>())).ReturnsAsync(15);
        ids.Setup(x => x.NextIdAsync(IdType.MessageId, 1001, 1, It.IsAny<CancellationToken>())).ReturnsAsync(99);

        var saga = new UpdateMessagePinnedSaga(
            new UpdateMessagePinnedSagaId("updatemessagepinnedsaga-" + Guid.NewGuid()),
            Mock.Of<IEventStore>(),
            ids.Object);

        var req = MakeReq(1001);
        var chatPeer = new Peer(PeerType.Chat, 50001);
        saga.ApplyEvents([
            WrapEvent<UpdateMessagePinnedSaga, UpdateMessagePinnedSagaId, UpdateMessagePinnedStartedSagaEvent>(
                new UpdateMessagePinnedStartedSagaEvent(req, [new SimpleMessageItem(1001, 7, PeerType.Chat, 50001)], chatPeer, pinned: true, pmOneSide: false, silent: false),
                saga.Id, 1)
        ]);

        await saga.HandleAsync(
            WrapEvent<MessageAggregate, MessageId, MessagePinnedUpdatedEvent>(
                new MessagePinnedUpdatedEvent(req, 1001, 7, pinned: true, chatPeer, post: false),
                MessageId.Create(1001, 7)),
            Mock.Of<ISagaContext>(),
            CancellationToken.None);

        var published = new List<ICommand>();
        var commandBus = new Mock<ICommandBus>();
        commandBus
            .Setup(b => b.PublishAsync(It.IsAny<ICommand<TempAggregate, TempId, IExecutionResult>>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<TempAggregate, TempId, IExecutionResult>, CancellationToken>((cmd, _) => published.Add(cmd))
            .ReturnsAsync(ExecutionResult.Success());
        await saga.PublishAsync(commandBus.Object, CancellationToken.None);

        var startSend = published.OfType<StartSendMessageCommand>().Single();
        var serviceMsg = startSend.SendMessageItems.Single().MessageItem;
        // Must own the outbox message under the sender (PeerType.User, 1001), NOT (PeerType.Chat, 50001)!
        serviceMsg.OwnerPeer.PeerType.ShouldBe(PeerType.User);
        serviceMsg.OwnerPeer.PeerId.ShouldBe(1001);
        serviceMsg.ToPeer.ShouldBe(chatPeer);
    }
}
