namespace MyTelegram.ReadModel.Impl;

public class ImportedContactReadModel : IImportedContactReadModel,
    IAmReadModelFor<ImportedContactAggregate, ImportedContactId, SingleContactImportedEvent>,
    IAmReadModelFor<ImportedContactAggregate, ImportedContactId, ImportedContactSavedEvent>,
    IAmReadModelFor<ImportedContactAggregate, ImportedContactId, ImportedContactDeletedEvent>,
    IAmReadModelFor<ImportedContactAggregate, ImportedContactId, ImportedContactTargetUserUpdatedEvent>
{
    public virtual string FirstName { get; private set; } = default!;
    public virtual string Id { get; private set; } = null!;
    public virtual string? LastName { get; private set; }
    public virtual string Phone { get; private set; } = null!;
    public virtual long SelfUserId { get; private set; }
    public virtual long TargetUserId { get; private set; }
    public virtual int Date { get; private set; }
    public virtual long? Version { get; set; }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ImportedContactAggregate, ImportedContactId, SingleContactImportedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        Id = domainEvent.AggregateIdentity.Value;
        SelfUserId = domainEvent.AggregateEvent.SelfUserId;
        TargetUserId = domainEvent.AggregateEvent.PhoneContact.UserId;
        Phone = domainEvent.AggregateEvent.PhoneContact.Phone;
        FirstName = domainEvent.AggregateEvent.PhoneContact.FirstName;
        LastName = domainEvent.AggregateEvent.PhoneContact.LastName;
        Date = domainEvent.AggregateEvent.PhoneContact.Date > 0
            ? domainEvent.AggregateEvent.PhoneContact.Date
            : (int)domainEvent.Timestamp.ToUnixTimeSeconds();
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ImportedContactAggregate, ImportedContactId, ImportedContactSavedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        Id = domainEvent.AggregateIdentity.Value;
        SelfUserId = domainEvent.AggregateEvent.SelfUserId;
        TargetUserId = domainEvent.AggregateEvent.PhoneContact.UserId;
        Phone = domainEvent.AggregateEvent.PhoneContact.Phone;
        FirstName = domainEvent.AggregateEvent.PhoneContact.FirstName;
        LastName = domainEvent.AggregateEvent.PhoneContact.LastName;
        Date = domainEvent.AggregateEvent.PhoneContact.Date > 0
            ? domainEvent.AggregateEvent.PhoneContact.Date
            : (int)domainEvent.Timestamp.ToUnixTimeSeconds();
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ImportedContactAggregate, ImportedContactId, ImportedContactDeletedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        context.MarkForDeletion();
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ImportedContactAggregate, ImportedContactId, ImportedContactTargetUserUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        TargetUserId = domainEvent.AggregateEvent.TargetUserId;
        return Task.CompletedTask;
    }
}
