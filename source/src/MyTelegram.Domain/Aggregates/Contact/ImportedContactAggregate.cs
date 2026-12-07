namespace MyTelegram.Domain.Aggregates.Contact;

[EnableAutoGeneration]
public class
    ImportedContactAggregate : SnapshotAggregateRoot<ImportedContactAggregate, ImportedContactId,
        ImportedContactSnapshot>
{
    private readonly ImportedContactState _state = new();

    public ImportedContactAggregate(ImportedContactId id) : base(id, SnapshotEveryFewVersionsStrategy.Default)
    {
        Register(_state);
    }

    public void ImportContacts(RequestInfo requestInfo,
        long selfUserId,
        IReadOnlyCollection<PhoneContact> phoneContacts)
    {
        Emit(new ContactsImportedEvent(requestInfo, selfUserId, phoneContacts));
    }

    [DoNotInheritRequestCommand]
    public void ImportSingleContact(RequestInfo requestInfo, long selfUserId,
        PhoneContact phoneContact)
    {
        Emit(new SingleContactImportedEvent(requestInfo, selfUserId, phoneContact));
    }

    public void SaveImportedContact(long selfUserId, PhoneContact phoneContact)
    {
        Emit(new ImportedContactSavedEvent(selfUserId, phoneContact));
    }

    public void DeleteImportedContact(long selfUserId, string phone)
    {
        if (IsNew || _state.IsDeleted)
        {
            return;
        }

        Emit(new ImportedContactDeletedEvent(selfUserId, phone));
    }

    public void UpdateTargetUserId(long selfUserId, string phone, long targetUserId)
    {
        if (IsNew || _state.IsDeleted)
        {
            return;
        }

        Emit(new ImportedContactTargetUserUpdatedEvent(selfUserId, phone, targetUserId));
    }

    protected override Task<ImportedContactSnapshot> CreateSnapshotAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(new ImportedContactSnapshot(_state.SelfUserId,
            _state.TargetUserId,
            _state.Phone,
            _state.FirstName,
            _state.LastName,
            _state.Date,
            _state.IsDeleted));
    }

    protected override Task LoadSnapshotAsync(ImportedContactSnapshot snapshot,
        ISnapshotMetadata metadata,
        CancellationToken cancellationToken)
    {
        _state.LoadSnapshot(snapshot);
        return Task.CompletedTask;
    }
}
