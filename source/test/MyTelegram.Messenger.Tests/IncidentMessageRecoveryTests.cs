using global::EventFlow.Aggregates;
using global::EventFlow.ReadStores;
using Moq;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.ReadModel.Impl;

namespace MyTelegram.Messenger.Tests;

public sealed class IncidentMessageRecoveryTests
{
    private static readonly Peer Channel = new(PeerType.Channel, 123);
    private static readonly MessageItem Original = new(Channel, Channel, new Peer(PeerType.User, 77),
        77, 42, "", 1700000000, 17, true, TopMsgId: 21, EncryptedData: new byte[] { 1, 2, 3 });

    [Fact]
    public async Task Recovery_preserves_history_without_a_new_send_or_second_restore()
    {
        var id = MessageId.Create(123, 42);
        var message = new MessageAggregate(id);
        var info = RequestInfo.Empty with { UserId = 77, RequestId = Guid.NewGuid() };
        message.CreateOutboxMessage(info, Original);
        message.UpdateMessageReactions(info, 88, [new Reaction(88, "👍", null)]);
        message.DeleteChannelMessage(info);
        var handler = new RestoreIncidentMessageCommandHandler();
        var version = message.Version;
        var command = new RestoreIncidentMessageCommand(id, version, info.RequestId, 77, 9);
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.ExecuteAsync(message,
            new RestoreIncidentMessageCommand(id, version, Guid.NewGuid(), 77, 9), default));
        Assert.True(message.IsChannelDeleted);
        await handler.ExecuteAsync(message, command, default);
        Assert.False(message.IsChannelDeleted);
        Assert.Null(message.ChannelDeletionRequestId);
        Assert.Equal(version + 1, message.Version);
        var restored = Assert.IsType<IncidentMessageRestoredEvent>(message.UncommittedEvents.Last().AggregateEvent);
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.ExecuteAsync(message, command, default));
        var evt = new Mock<IDomainEvent<MessageAggregate, MessageId, IncidentMessageRestoredEvent>>();
        evt.SetupGet(x => x.AggregateIdentity).Returns(id);
        evt.SetupGet(x => x.AggregateEvent).Returns(restored);
        var projection = new MessageReadModel();
        await projection.ApplyAsync(Mock.Of<IReadModelContext>(), evt.Object, default);
        Assert.Equal(Original.Date, projection.Date);
        Assert.Equal(Original.MessageId, projection.MessageId);
        Assert.Equal(Original.TopMsgId, projection.TopMsgId);
        Assert.Equal(Original.EncryptedData!.Value.ToArray(), projection.EncryptedData!.Value.ToArray());
        Assert.Single(projection.Reactions!);
    }

    [Fact]
    public async Task Thread_requires_original_version_and_exactly_one_decrement()
    {
        var id = MessageId.Create(123, 21);
        var root = new MessageAggregate(id);
        root.CreateOutboxMessage(RequestInfo.Empty, Original with
        {
            MessageId = 21, TopMsgId = null, Reply = new MessageReply(null, 4, 45, 47, null)
        });
        root.DecrementMessageReply(46);
        var handler = new RestoreIncidentReplyCountCommandHandler();
        var command = new RestoreIncidentReplyCountCommand(id, root.Version, 4, 10);
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.ExecuteAsync(root,
            new RestoreIncidentReplyCountCommand(id, root.Version, 6, 10), default));
        await handler.ExecuteAsync(root, command, default);
        Assert.Equal(4, Assert.IsType<IncidentReplyCountRestoredEvent>(
            root.UncommittedEvents.Last().AggregateEvent).Replies);
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.ExecuteAsync(root, command, default));
    }
}
