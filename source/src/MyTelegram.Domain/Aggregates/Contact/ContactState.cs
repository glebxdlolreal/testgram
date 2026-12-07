#pragma warning disable CS8618

namespace MyTelegram.Domain.Aggregates.Contact;

public class ContactState : AggregateState<ContactAggregate, ContactId, ContactState>,
        IApply<ContactAddedEvent>,
        IApply<ContactCreatedEvent>,
        IApply<ContactDeletedEvent>,
        IApply<ContactProfilePhotoChangedEvent>,
        IApply<ContactNoteUpdatedEvent>,
        IApply<ContactPhoneUpdatedEvent>

{
    public string FirstName { get; private set; }

    public string? LastName { get; private set; }
    public string Phone { get; private set; }
    public long SelfUserId { get; private set; }

    public long TargetUserId { get; private set; }
    //public bool AddPhonePrivacyException { get; private set;}
    public long? PhotoId { get; private set; }
    public string? NoteText { get; private set; }
    public byte[]? NoteEntities { get; private set; }
    public bool IsDeleted { get; private set; }

    public void Apply(ContactAddedEvent aggregateEvent)
    {
        SelfUserId = aggregateEvent.SelfUserId;
        TargetUserId = aggregateEvent.TargetUserId;
        Phone = aggregateEvent.Phone;
        FirstName = aggregateEvent.FirstName;
        LastName = aggregateEvent.LastName;
        IsDeleted = false;
        if (aggregateEvent.UpdateNote)
        {
            NoteText = aggregateEvent.NoteText;
            NoteEntities = aggregateEvent.NoteEntities;
        }
    }

    public void Apply(ContactDeletedEvent aggregateEvent)
    {
        IsDeleted = true;
        NoteText = null;
        NoteEntities = null;
        PhotoId = null;
    }

    public void LoadSnapshot(ContactSnapshot snapshot)
    {
        SelfUserId = snapshot.SelfUserId;
        TargetUserId = snapshot.TargetUserId;
        Phone = snapshot.Phone;
        FirstName = snapshot.FirstName;
        LastName = snapshot.LastName;
        PhotoId = snapshot.PhotoId;
        NoteText = snapshot.NoteText;
        NoteEntities = snapshot.NoteEntities;
        IsDeleted = snapshot.IsDeleted;
        //AddPhonePrivacyException = snapshot.AddPhonePrivacyException;
    }

    public void Apply(ContactProfilePhotoChangedEvent aggregateEvent)
    {
        if (aggregateEvent.Save)
        {
            PhotoId = aggregateEvent.PhotoId == 0 ? null : aggregateEvent.PhotoId;
        }
    }

    public void Apply(ContactNoteUpdatedEvent aggregateEvent)
    {
        NoteText = aggregateEvent.NoteText;
        NoteEntities = aggregateEvent.NoteEntities;
    }

    public void Apply(ContactPhoneUpdatedEvent aggregateEvent)
    {
        Phone = aggregateEvent.Phone;
    }

    public void Apply(ContactCreatedEvent aggregateEvent)
    {
        SelfUserId = aggregateEvent.SelfUserId;
        TargetUserId = aggregateEvent.TargetUserId;
        Phone = aggregateEvent.Phone;
        FirstName = aggregateEvent.FirstName;
        LastName = aggregateEvent.LastName;
        IsDeleted = false;
        if (aggregateEvent.UpdateNote)
        {
            NoteText = aggregateEvent.NoteText;
            NoteEntities = aggregateEvent.NoteEntities;
        }
    }
}
