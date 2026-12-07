namespace MyTelegram.ReadModel.Impl;

public class ContactReadModel : IContactReadModel,
    IAmReadModelFor<ContactAggregate, ContactId, ContactAddedEvent>,
    IAmReadModelFor<ContactAggregate, ContactId, ContactDeletedEvent>,
    IAmReadModelFor<ContactAggregate, ContactId, ContactProfilePhotoChangedEvent>,
    IAmReadModelFor<ContactAggregate, ContactId, ContactNoteUpdatedEvent>,
    IAmReadModelFor<ContactAggregate, ContactId, ContactPhoneUpdatedEvent>,
    IAmReadModelFor<ContactAggregate, ContactId, ContactCreatedEvent>
{
    public virtual string FirstName { get; private set; } = default!;
    public virtual string Id { get; private set; } = null!;
    public virtual string? LastName { get; private set; }
    public virtual string Phone { get; private set; } = null!;
    public virtual long SelfUserId { get; private set; }
    public virtual long TargetUserId { get; private set; }
    public long? PhotoId { get; private set; }
    public string? NoteText { get; private set; }
    public byte[]? NoteEntities { get; private set; }
    public virtual long? Version { get; set; }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ContactAggregate, ContactId, ContactAddedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        Id = domainEvent.AggregateIdentity.Value;
        SelfUserId = domainEvent.AggregateEvent.SelfUserId;
        TargetUserId = domainEvent.AggregateEvent.TargetUserId;
        Phone = domainEvent.AggregateEvent.Phone;
        FirstName = domainEvent.AggregateEvent.FirstName;
        LastName = domainEvent.AggregateEvent.LastName;
        if (domainEvent.AggregateEvent.UpdateNote)
        {
            NoteText = domainEvent.AggregateEvent.NoteText;
            NoteEntities = domainEvent.AggregateEvent.NoteEntities;
        }

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ContactAggregate, ContactId, ContactDeletedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        context.MarkForDeletion();

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ContactAggregate, ContactId, ContactProfilePhotoChangedEvent> domainEvent, CancellationToken cancellationToken)
    {
        if (domainEvent.AggregateEvent.Save)
        {
            PhotoId = domainEvent.AggregateEvent.PhotoId == 0 ? null : domainEvent.AggregateEvent.PhotoId;
        }

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ContactAggregate, ContactId, ContactNoteUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        NoteText = domainEvent.AggregateEvent.NoteText;
        NoteEntities = domainEvent.AggregateEvent.NoteEntities;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ContactAggregate, ContactId, ContactPhoneUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        Phone = domainEvent.AggregateEvent.Phone;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ContactAggregate, ContactId, ContactCreatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        Id = domainEvent.AggregateIdentity.Value;
        SelfUserId = domainEvent.AggregateEvent.SelfUserId;
        TargetUserId = domainEvent.AggregateEvent.TargetUserId;
        Phone = domainEvent.AggregateEvent.Phone;
        FirstName = domainEvent.AggregateEvent.FirstName;
        LastName = domainEvent.AggregateEvent.LastName;
        if (domainEvent.AggregateEvent.UpdateNote)
        {
            NoteText = domainEvent.AggregateEvent.NoteText;
            NoteEntities = domainEvent.AggregateEvent.NoteEntities;
        }

        return Task.CompletedTask;
    }
}