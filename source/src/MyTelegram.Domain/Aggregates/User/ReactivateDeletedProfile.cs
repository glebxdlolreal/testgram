namespace MyTelegram.Domain.Aggregates.User;

public sealed class DeletedProfileReactivatedEvent(long userId, long deletion, string operatorId)
    : AggregateEvent<UserAggregate, UserId>
{
    public const string Operation = "incident-20261218-profiles7-v1";
    public long UserId { get; } = userId;
    public long Deletion { get; } = deletion;
    public string OperatorId { get; } = operatorId;
    public string OperationId => Operation;
}

// Pin both the original deletion and the stream tip after history attachment.
// A subsequent deletion, even of the same ID, is never eligible.
public sealed class ReactivateDeletedProfileCommand(long userId, string operatorId)
    : Command<UserAggregate, UserId, IExecutionResult>(UserId.Create(userId))
{
    public static (long Deletion, int Version) Target(long id) => id switch
    {
        1474613650 => (894165, 19),
        1474613685 => (894422, 10),
        1474613641 => (894695, 30),
        1474613687 => (894840, 10),
        1474613688 => (895421, 10),
        1474613693 => (895781, 16),
        1474613695 => (895979, 10),
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    internal void Apply(UserAggregate aggregate) => aggregate.ReactivateDeletedProfile(userId, operatorId);
}

public sealed class ReactivateDeletedProfileCommandHandler
    : CommandHandler<UserAggregate, UserId, ReactivateDeletedProfileCommand>
{
    public override Task ExecuteAsync(UserAggregate aggregate, ReactivateDeletedProfileCommand command,
        CancellationToken cancellationToken)
    {
        command.Apply(aggregate);
        return Task.CompletedTask;
    }
}
