namespace MyTelegram.Domain.Aggregates.Contact;

public class ImportedContactSnapshot(
    long selfUserId,
    long targetUserId,
    string phone,
    string firstName,
    string? lastName,
    int date = 0,
    bool isDeleted = false)
    : ISnapshot
{
    public string FirstName { get; } = firstName;
    public string? LastName { get; } = lastName;
    public string Phone { get; } = phone;
    public int Date { get; } = date;
    public bool IsDeleted { get; } = isDeleted;

    public long SelfUserId { get; } = selfUserId;
    public long TargetUserId { get; } = targetUserId;
}
