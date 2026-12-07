namespace MyTelegram.Domain.Aggregates.Contact;

public class ContactSnapshot(
    long selfUserId,
    long targetUserId,
    string phone,
    string firstName,
    string? lastName,
    long? photoId,
    string? noteText = null,
    byte[]? noteEntities = null,
    bool isDeleted = false)
    : ISnapshot
{
    public string FirstName { get; } = firstName;
    public string? LastName { get; } = lastName;
    public long? PhotoId { get; } = photoId;
    public string? NoteText { get; } = noteText;
    public byte[]? NoteEntities { get; } = noteEntities;
    public bool IsDeleted { get; } = isDeleted;
    public string Phone { get; } = phone;

    public long SelfUserId { get; } = selfUserId;
    public long TargetUserId { get; } = targetUserId;
}
