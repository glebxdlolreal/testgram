namespace MyTelegram.Domain.Aggregates.Contact;

public class ImportedContactState : AggregateState<ImportedContactAggregate, ImportedContactId, ImportedContactState>,
    IApply<SingleContactImportedEvent>,
    IApply<ImportedContactSavedEvent>,
    IApply<ContactsImportedEvent>,
    IApply<ImportedContactDeletedEvent>,
    IApply<ImportedContactTargetUserUpdatedEvent>

{
    public string FirstName { get; private set; } = null!;
    public string? LastName { get; private set; }
    public string Phone { get; private set; } = null!;
    public long SelfUserId { get; private set; }
    public long TargetUserId { get; private set; }
    public int Date { get; private set; }
    public bool IsDeleted { get; private set; }

    public void Apply(ContactsImportedEvent aggregateEvent)
    {
    }

    public void Apply(SingleContactImportedEvent aggregateEvent)
    {
        SelfUserId = aggregateEvent.SelfUserId;
        TargetUserId = aggregateEvent.PhoneContact.UserId;
        Phone = aggregateEvent.PhoneContact.Phone;
        FirstName = aggregateEvent.PhoneContact.FirstName;
        LastName = aggregateEvent.PhoneContact.LastName;
        Date = aggregateEvent.PhoneContact.Date;
        IsDeleted = false;
    }

    public void Apply(ImportedContactSavedEvent aggregateEvent)
    {
        SelfUserId = aggregateEvent.SelfUserId;
        TargetUserId = aggregateEvent.PhoneContact.UserId;
        Phone = aggregateEvent.PhoneContact.Phone;
        FirstName = aggregateEvent.PhoneContact.FirstName;
        LastName = aggregateEvent.PhoneContact.LastName;
        Date = aggregateEvent.PhoneContact.Date;
        IsDeleted = false;
    }

    public void Apply(ImportedContactDeletedEvent aggregateEvent)
    {
        IsDeleted = true;
    }

    public void Apply(ImportedContactTargetUserUpdatedEvent aggregateEvent)
    {
        TargetUserId = aggregateEvent.TargetUserId;
    }

    public void LoadSnapshot(ImportedContactSnapshot snapshot)
    {
        SelfUserId = snapshot.SelfUserId;
        TargetUserId = snapshot.TargetUserId;
        Phone = snapshot.Phone;
        FirstName = snapshot.FirstName;
        LastName = snapshot.LastName;
        Date = snapshot.Date;
        IsDeleted = snapshot.IsDeleted;
    }
}
