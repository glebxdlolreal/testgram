namespace MyTelegram.Domain.Aggregates.User;

// Only the offline incident runner constructs this command after checking the
// deletion, owner review, registration cooldown and fresh sign-in proof.
public sealed class RestoreVerifiedPhoneCommand(long userId, string phone, long proofEvent, long expires)
    : Command<UserAggregate, UserId, IExecutionResult>(UserId.Create(userId))
{
    internal void Apply(UserAggregate aggregate) =>
        aggregate.RestoreVerifiedPhone(userId, phone, proofEvent, expires);
}

public sealed class RestoreVerifiedPhoneCommandHandler
    : CommandHandler<UserAggregate, UserId, RestoreVerifiedPhoneCommand>
{
    public override Task ExecuteAsync(UserAggregate aggregate, RestoreVerifiedPhoneCommand command,
        CancellationToken cancellationToken)
    {
        command.Apply(aggregate);
        return Task.CompletedTask;
    }
}
