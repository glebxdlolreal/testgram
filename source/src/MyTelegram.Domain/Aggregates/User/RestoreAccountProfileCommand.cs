namespace MyTelegram.Domain.Aggregates.User;

// Empty last name and bio mean "clear", never "leave unchanged" in a reviewed snapshot.
public sealed record IncidentProfile(string FirstName, string LastName, string About);

/// <summary>Offline correction of a reviewed profile. The journal supplies the request ID and version.</summary>
public sealed class RestoreAccountProfileCommand(UserId id, RequestInfo request, int version,
    IncidentProfile before, IncidentProfile after)
    : RequestCommand2<UserAggregate, UserId, IExecutionResult>(id, request)
{
    internal void Apply(UserAggregate aggregate) =>
        aggregate.RestoreAccountProfile(RequestInfo, version, before, after);
}

public sealed class RestoreAccountProfileCommandHandler
    : CommandHandler<UserAggregate, UserId, RestoreAccountProfileCommand>
{
    public override Task ExecuteAsync(UserAggregate aggregate, RestoreAccountProfileCommand command,
        CancellationToken cancellationToken)
    {
        command.Apply(aggregate);
        return Task.CompletedTask;
    }
}
