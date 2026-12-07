namespace MyTelegram;

public class PhoneContact(
    long userId,
    string phone,
    string firstName,
    string? lastName,
    long clientId,
    bool updateNote = false,
    string? noteText = null,
    byte[]? noteEntities = null)
{
    public long ClientId { get; } = clientId;
    public string FirstName { get; } = firstName;
    public string? LastName { get; } = lastName;
    public string Phone { get; } = phone;

    public long UserId { get; } = userId;
    public bool UpdateNote { get; } = updateNote;
    public string? NoteText { get; } = noteText;
    public byte[]? NoteEntities { get; } = noteEntities;
}