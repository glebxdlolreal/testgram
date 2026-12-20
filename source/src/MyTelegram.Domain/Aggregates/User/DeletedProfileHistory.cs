namespace MyTelegram.Domain.Aggregates.User;

// Historical values only. Never use this record for login, name resolution or premium checks.
public sealed record DeletedProfileHistory(long UserId, long Deletion, string FirstName, string? LastName,
    int? NameChangeDate, string? UserName, List<HistoricalUsername>? Usernames, int? UserNameUpdateDate,
    string? About, int AccountTtl, bool Premium, long? ProfilePhotoId, int? ProfilePhotoUpdateDate,
    long? EmojiStatusDocumentId, int? EmojiStatusValidUntil, long? EmojiStatusCollectibleId,
    List<long> RecentEmojiStatuses, PeerColor? Color, PeerColor? ProfileColor,
    BusinessWorkHoursItem? BusinessWorkHoursSettings, BusinessLocationItem? BusinessLocationSettings,
    BusinessIntroItem? BusinessIntroSettings);

public sealed record HistoricalUsername(string Username, bool Editable, bool Active);
public sealed class DeletedProfileHistoryAttachedEvent(DeletedProfileHistory history)
    : AggregateEvent<UserAggregate, UserId>
{
    public DeletedProfileHistory History { get; } = history;
}

public sealed class AttachDeletedProfileHistoryCommand(UserId id, int expectedVersion, DeletedProfileHistory history)
    : Command<UserAggregate, UserId, IExecutionResult>(id)
{
    internal void Apply(UserAggregate aggregate) => aggregate.AttachHistory(expectedVersion, history);
}

public sealed class AttachDeletedProfileHistoryCommandHandler
    : CommandHandler<UserAggregate, UserId, AttachDeletedProfileHistoryCommand>
{
    public override Task ExecuteAsync(UserAggregate aggregate, AttachDeletedProfileHistoryCommand command,
        CancellationToken cancellationToken)
    {
        command.Apply(aggregate);
        return Task.CompletedTask;
    }
}
