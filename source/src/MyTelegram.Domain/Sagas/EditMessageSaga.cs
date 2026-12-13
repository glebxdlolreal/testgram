namespace MyTelegram.Domain.Sagas;

public class EditMessageSaga : MyInMemoryAggregateSaga<EditMessageSaga, EditMessageSagaId, EditMessageSagaLocator>,
ISagaIsStartedBy<MessageAggregate, MessageId, OutboxMessageEditedEventV2>,
        ISagaHandles<MessageAggregate, MessageId, InboxMessageEditedEventV2>
{
    private readonly IIdGenerator _idGenerator;
    private readonly EditMessageState _state = new();

    public EditMessageSaga(EditMessageSagaId id, IEventStore eventStore, IIdGenerator idGenerator) : base(id, eventStore)
    {
        _idGenerator = idGenerator;
        Register(_state);
    }

    public async Task HandleAsync(IDomainEvent<MessageAggregate, MessageId, InboxMessageEditedEventV2> domainEvent,
        ISagaContext sagaContext,
        CancellationToken cancellationToken)
    {
        Emit(new EditInboxMessageStartedSagaEvent(
            domainEvent.AggregateEvent.OldMessageItem,
            domainEvent.AggregateEvent.NewMessageItem));
        if (!domainEvent.AggregateEvent.IsSkipped)
        {
            await HandleEditInboxCompletedAsync(domainEvent.AggregateEvent.OldMessageItem.OwnerPeer.PeerId);
        }
        await HandleEditCompletedAsync();
    }

    public async Task HandleAsync(IDomainEvent<MessageAggregate, MessageId, OutboxMessageEditedEventV2> domainEvent,
        ISagaContext sagaContext,
        CancellationToken cancellationToken)
    {
        Emit(new EditOutboxMessageStartedSagaEvent(
            domainEvent.AggregateEvent.RequestInfo,
            domainEvent.AggregateEvent.OldMessageItem,
            domainEvent.AggregateEvent.NewMessageItem
        ));

        await HandleEditOutboxCompletedAsync(domainEvent.AggregateEvent.OldMessageItem.OwnerPeer.PeerId);

        EditInbox(domainEvent.AggregateEvent);
        await HandleEditCompletedAsync();
    }

    private void EditInbox(OutboxMessageEditedEventV2 aggregateEvent)
    {
        var oldItem = aggregateEvent.OldMessageItem;
        var newItem = aggregateEvent.NewMessageItem;
        var textChanged = newItem.Message != oldItem.Message ||
                          newItem.InboxMessageEncryptedData != null ||
                          (oldItem.EncryptedData != null && newItem.EncryptedData == null);

        if (aggregateEvent.OldMessageItem.InboxItems?.Count > 0)
        {
            foreach (var inboxItem in aggregateEvent.OldMessageItem.InboxItems)
            {
                var command = new EditInboxMessageCommand(
                    MessageId.Create(inboxItem.InboxOwnerPeerId, inboxItem.InboxMessageId),
                    _state.RequestInfo,
                    inboxItem.InboxMessageId,
                    textChanged ? newItem.Message : null,
                    newItem.EditDate ?? DateTime.UtcNow.ToTimestamp(),
                    newItem.Entities,
                    newItem.Media ?? new TMessageMediaEmpty(),
                    newItem.ReplyMarkup,
                    newItem.InvertMedia,
                    newItem.Hashtags,
                    // With message encryption on, the text travels only encrypted, once per owner: the
                    // recipient's copy needs its own ciphertext or it keeps showing the old text.
                    textChanged ? newItem.InboxMessageEncryptedData : null,
                    sourceEditVersion: newItem.EditVersion,
                    richMessage: newItem.RichMessage
                );
                Publish(command);
            }
        }
    }

    private Task HandleEditCompletedAsync()
    {
        if (_state.IsCompleted)
        {
            return CompleteAsync();
        }
        return Task.CompletedTask;
    }

    private async Task HandleEditInboxCompletedAsync(long inboxOwnerPeerId)
    {
        var pts = await _idGenerator.NextIdAsync(IdType.Pts, inboxOwnerPeerId);
        var oldMessageItem = _state.OldInboxMessageItem;
        var newMessageItem = _state.NewInboxMessageItem with { Pts = pts };

        Emit(new InboxMessageEditCompletedSagaEvent(oldMessageItem, newMessageItem));
    }
    private async Task HandleEditOutboxCompletedAsync(long outboxOwnerPeerId)
    {
        // A quick reply message is outside the update sequence: its edit takes no pts.
        var pts = _state.NewMessageItem.QuickReplyItem != null
            ? 0
            : await _idGenerator.NextIdAsync(IdType.Pts, outboxOwnerPeerId);
        var oldMessageItem = _state.OldMessageItem;
        var newMessageItem = _state.NewMessageItem with { Pts = pts };
        Emit(new OutboxMessageEditCompletedSagaEvent(_state.RequestInfo, oldMessageItem, newMessageItem));
    }
}
