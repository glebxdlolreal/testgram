namespace MyTelegram.Domain.Aggregates.Contact;

[EnableAutoGeneration]
public class ContactAggregate : SnapshotAggregateRoot<ContactAggregate, ContactId, ContactSnapshot>
{
    private readonly ContactState _state = new();

    public ContactAggregate(ContactId id) : base(id, SnapshotEveryFewVersionsStrategy.Default)
    {
        Register(_state);
    }

    public void UpdateContactProfilePhoto(RequestInfo requestInfo, long selfUserId, long targetUserId, long photoId,
        bool suggest, IPhoto? suggestPhoto, bool save = true)
    {
        Specs.AggregateIsCreated.ThrowFirstDomainErrorIfNotSatisfied(this);
        Emit(new ContactProfilePhotoChangedEvent(requestInfo, selfUserId, targetUserId, photoId, suggest,
            suggestPhoto, save));
    }

    public void UpdateContactNote(RequestInfo requestInfo, long selfUserId, long targetUserId, string? noteText,
        byte[]? noteEntities)
    {
        Specs.AggregateIsCreated.ThrowFirstDomainErrorIfNotSatisfied(this);
        Emit(new ContactNoteUpdatedEvent(requestInfo, selfUserId, targetUserId, noteText, noteEntities));
    }

    public void AddContact(RequestInfo requestInfo,
        long selfUserId,
        long targetUserId,
        string phone,
        string firstName,
        string? lastName,
        bool addPhonePrivacyException,
        bool updateNote = false,
        string? noteText = null,
        byte[]? noteEntities = null)
    {
        Emit(new ContactAddedEvent(requestInfo,
            selfUserId,
            targetUserId,
            phone,
            firstName,
            lastName,
            addPhonePrivacyException,
            updateNote,
            noteText,
            noteEntities));
    }

    public void CreateContact(long selfUserId,
        long targetUserId,
        string phone,
        string firstName,
        string? lastName,
        bool addPhonePrivacyException,
        bool updateNote = false,
        string? noteText = null,
        byte[]? noteEntities = null)
    {
        Emit(new ContactCreatedEvent(selfUserId,
            targetUserId,
            phone,
            firstName,
            lastName,
            addPhonePrivacyException,
            updateNote,
            noteText,
            noteEntities));
    }

    public void DeleteContact(RequestInfo requestInfo,
        long targetUserId)
    {
        Specs.AggregateIsCreated.ThrowFirstDomainErrorIfNotSatisfied(this);
        if (_state.IsDeleted)
        {
            return;
        }

        Emit(new ContactDeletedEvent(requestInfo, targetUserId));
    }

    public void UpdateContactPhone(long selfUserId, long targetUserId, string phone)
    {
        Specs.AggregateIsCreated.ThrowFirstDomainErrorIfNotSatisfied(this);
        if (_state.IsDeleted)
        {
            return;
        }

        Emit(new ContactPhoneUpdatedEvent(selfUserId, targetUserId, phone));
    }

    protected override Task<ContactSnapshot> CreateSnapshotAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(new ContactSnapshot(_state.SelfUserId,
            _state.TargetUserId,
            _state.Phone,
            _state.FirstName,
            _state.LastName,
            _state.PhotoId,
            _state.NoteText,
            _state.NoteEntities,
            _state.IsDeleted
        ));
    }

    protected override Task LoadSnapshotAsync(ContactSnapshot snapshot,
        ISnapshotMetadata metadata,
        CancellationToken cancellationToken)
    {
        _state.LoadSnapshot(snapshot);
        return Task.CompletedTask;
    }
}