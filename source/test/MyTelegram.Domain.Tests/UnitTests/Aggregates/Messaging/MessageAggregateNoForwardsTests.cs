using EventFlow.ReadStores;
using MyTelegram.ReadModel.Impl;
using MyTelegram.Schema;
using MyTelegram.Schema.Extensions;

namespace MyTelegram.Domain.Tests.UnitTests.Aggregates.Messaging;

public class MessageAggregateNoForwardsTests : TestsFor<MessageAggregate>
{
    public MessageAggregateNoForwardsTests()
    {
        Fixture.Customize<MessageId>(c => c.FromFactory(() => MessageId.Create(2010001, 42)));
    }

    [Fact]
    public void ExpireNoForwardsRequest_On_Unexpired_Request_Emits_Event_And_Updates_State_Without_EditDate()
    {
        var item = CreateServiceMessageItem(new TMessageActionNoForwardsRequest
        {
            Expired = false,
            PrevValue = true,
            NewValue = false
        }, MessageActionType.NoForwardsRequest);
        var id = MessageId.Create(2010001, 42);
        var created = ToDomainEvent<MessageAggregate, MessageId, OutboxMessageCreatedEvent>(
            id, new OutboxMessageCreatedEvent(A<RequestInfo>(), item, null, null, false, 1, null, null), 1);
        Sut.ApplyEvents([created]);

        var requestInfo = A<RequestInfo>() with { UserId = item.OwnerPeer.PeerId };
        Sut.ExpireNoForwardsRequest(requestInfo);

        var uncommitted = Sut.UncommittedEvents.Single().AggregateEvent
            .ShouldBeOfType<MessageNoForwardsRequestExpiredEvent>();
        uncommitted.MessageItem.MessageAction.ShouldBeOfType<TMessageActionNoForwardsRequest>();

        var expiredDomainEvent = ToDomainEvent<MessageAggregate, MessageId, MessageNoForwardsRequestExpiredEvent>(id, uncommitted, 2);
        var state = new MessageState();
        state.Apply((OutboxMessageCreatedEvent)created.GetAggregateEvent());
        state.Apply((MessageNoForwardsRequestExpiredEvent)expiredDomainEvent.GetAggregateEvent());

        var action = state.MessageItem.MessageAction.ShouldBeOfType<TMessageActionNoForwardsRequest>();
        action.Expired.ShouldBeTrue();
        action.PrevValue.ShouldBeTrue();
        action.NewValue.ShouldBeFalse();
        state.EditDate.ShouldBe(0);
        state.Edited.ShouldBeFalse();
        state.MessageItem.EditDate.ShouldBeNull();
    }

    [Fact]
    public void ExpireNoForwardsRequest_Is_Idempotent_When_Already_Expired()
    {
        var item = CreateServiceMessageItem(new TMessageActionNoForwardsRequest
        {
            Expired = false,
            PrevValue = true,
            NewValue = false
        }, MessageActionType.NoForwardsRequest);
        var id = MessageId.Create(2010001, 42);
        var created = ToDomainEvent<MessageAggregate, MessageId, InboxMessageCreatedEvent>(
            id, new InboxMessageCreatedEvent(A<RequestInfo>(), item, 10), 1);
        var alreadyExpired = ToDomainEvent<MessageAggregate, MessageId, MessageNoForwardsRequestExpiredEvent>(
            id, new MessageNoForwardsRequestExpiredEvent(A<RequestInfo>(), item), 2);
        Sut.ApplyEvents([created, alreadyExpired]);

        Sut.ExpireNoForwardsRequest(A<RequestInfo>());

        Sut.UncommittedEvents.ShouldBeEmpty();
    }

    [Fact]
    public void ExpireNoForwardsRequest_On_Non_Request_Message_Is_NoOp()
    {
        var item = CreateServiceMessageItem(new TMessageActionNoForwardsToggle
        {
            PrevValue = false,
            NewValue = true
        }, MessageActionType.NoForwardsToggle);
        var created = ToDomainEvent<MessageAggregate, MessageId, OutboxMessageCreatedEvent>(
            MessageId.Create(2010001, 42), new OutboxMessageCreatedEvent(A<RequestInfo>(), item, null, null, false, 1, null, null), 1);
        Sut.ApplyEvents([created]);

        Sut.ExpireNoForwardsRequest(A<RequestInfo>());

        Sut.UncommittedEvents.ShouldBeEmpty();
    }

    [Fact]
    public void ExpireNoForwardsRequest_On_Uncreated_Aggregate_Throws_DomainError()
    {
        Assert.Throws<DomainError>(() => Sut.ExpireNoForwardsRequest(A<RequestInfo>()));
    }

    [Fact]
    public async Task ExpireNoForwardsRequestCommandHandler_Delegates_To_Aggregate()
    {
        var id = MessageId.Create(2010001, 42);
        var aggregate = new MessageAggregate(id);
        var item = CreateServiceMessageItem(new TMessageActionNoForwardsRequest
        {
            Expired = false,
            PrevValue = true,
            NewValue = false
        }, MessageActionType.NoForwardsRequest);
        aggregate.ApplyEvents([
            ToDomainEvent<MessageAggregate, MessageId, OutboxMessageCreatedEvent>(
                id, new OutboxMessageCreatedEvent(A<RequestInfo>(), item, null, null, false, 1, null, null), 1)
        ]);

        var handler = new ExpireNoForwardsRequestCommandHandler();
        var command = new ExpireNoForwardsRequestCommand(id, A<RequestInfo>());

        await handler.ExecuteAsync(aggregate, command, CancellationToken.None);

        aggregate.UncommittedEvents.Single().AggregateEvent
            .ShouldBeOfType<MessageNoForwardsRequestExpiredEvent>();
    }

    [Fact]
    public async Task Incoming_topic_root_keeps_the_recipients_local_id_for_future_replies()
    {
        var item = CreateServiceMessageItem(new TMessageActionTopicCreate { Title = "Topic" }, MessageActionType.None)
            with { TopMsgId = 42, ForumTopic = true, PrivateTopicPeerRoot = 10 };
        var readModel = new MessageReadModel();
        await readModel.ApplyAsync(Mock<IReadModelContext>(), ADomainEvent<MessageAggregate, MessageId, InboxMessageCreatedEvent>(
            new InboxMessageCreatedEvent(A<RequestInfo>(), item, 10), MessageId.Create(2010001, 42), 1), CancellationToken.None);
        readModel.ForumTopic.ShouldBeTrue();
        readModel.TopMsgId.ShouldBe(42);
    }

    [Fact]
    public async Task MessageReadModel_ApplyAsync_Marks_Expired_True_Without_EditDate()
    {
        var item = CreateServiceMessageItem(new TMessageActionNoForwardsRequest
        {
            Expired = false,
            PrevValue = true,
            NewValue = false
        }, MessageActionType.NoForwardsRequest);
        var id = MessageId.Create(2010001, 42);
        var readModel = new MessageReadModel();
        var context = Mock<IReadModelContext>();

        await readModel.ApplyAsync(
            context,
            ADomainEvent<MessageAggregate, MessageId, InboxMessageCreatedEvent>(
                new InboxMessageCreatedEvent(A<RequestInfo>(), item, 10), id, 1),
            CancellationToken.None);

        readModel.EditDate.ShouldBeNull();
        readModel.MessageAction.ShouldBeOfType<TMessageActionNoForwardsRequest>().Expired.ShouldBeFalse();

        await readModel.ApplyAsync(
            context,
            ADomainEvent<MessageAggregate, MessageId, MessageNoForwardsRequestExpiredEvent>(
                new MessageNoForwardsRequestExpiredEvent(A<RequestInfo>(), item), id, 2),
            CancellationToken.None);

        var updatedAction = readModel.MessageAction.ShouldBeOfType<TMessageActionNoForwardsRequest>();
        updatedAction.Expired.ShouldBeTrue();
        updatedAction.PrevValue.ShouldBeTrue();
        updatedAction.NewValue.ShouldBeFalse();
        readModel.MessageActionData.ShouldBeNull();
        readModel.EditDate.ShouldBeNull();
    }

    [Fact]
    public async Task MessageReadModel_ApplyAsync_Reads_Legacy_Hex_MessageActionData_And_Clears_It()
    {
        var rawAction = new TMessageActionNoForwardsRequest
        {
            Expired = false,
            PrevValue = true,
            NewValue = false
        };
        var id = MessageId.Create(2010001, 42);
        var item = CreateServiceMessageItem(null, MessageActionType.NoForwardsRequest);
        var readModel = new MessageReadModel();
        var context = Mock<IReadModelContext>();

        await readModel.ApplyAsync(
            context,
            ADomainEvent<MessageAggregate, MessageId, OutboxMessageCreatedEvent>(
                new OutboxMessageCreatedEvent(A<RequestInfo>(), item, null, null, false, 1, null, null), id, 1),
            CancellationToken.None);

        typeof(MessageReadModel)
            .GetProperty(nameof(MessageReadModel.MessageActionData))!
            .SetValue(readModel, Convert.ToHexString(rawAction.ToBytes()));

        await readModel.ApplyAsync(
            context,
            ADomainEvent<MessageAggregate, MessageId, MessageNoForwardsRequestExpiredEvent>(
                new MessageNoForwardsRequestExpiredEvent(A<RequestInfo>(), item), id, 2),
            CancellationToken.None);

        var updatedAction = readModel.MessageAction.ShouldBeOfType<TMessageActionNoForwardsRequest>();
        updatedAction.Expired.ShouldBeTrue();
        updatedAction.PrevValue.ShouldBeTrue();
        updatedAction.NewValue.ShouldBeFalse();
        readModel.MessageActionData.ShouldBeNull();
        readModel.EditDate.ShouldBeNull();
    }

    private static MessageItem CreateServiceMessageItem(IMessageAction? action, MessageActionType actionType)
    {
        return new MessageItem(
            OwnerPeer: new Peer(PeerType.User, 2010001),
            ToPeer: new Peer(PeerType.User, 2010002),
            SenderPeer: new Peer(PeerType.User, 2010002),
            SenderUserId: 2010002,
            MessageId: 42,
            Message: string.Empty,
            Date: 1_700_000_000,
            RandomId: 123456789L,
            IsOut: false,
            SendMessageType: SendMessageType.MessageService,
            MessageType: MessageType.Text,
            MessageSubType: MessageSubType.Normal,
            MessageAction: action,
            MessageActionType: actionType);
    }
}
