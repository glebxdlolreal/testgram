namespace MyTelegram.Domain.Aggregates.Dialog;

public sealed class SetChatStyleCommand(DialogId aggregateId, RequestInfo requestInfo, long owner, Peer peer, byte[]? style, int date)
    : RequestCommand2<DialogAggregate, DialogId, IExecutionResult>(aggregateId, requestInfo)
{
    public long Owner { get; } = owner;
    public Peer Peer { get; } = peer;
    public byte[]? Style { get; } = style;
    public int Date { get; } = date;
}

public sealed class SetChatStyleCommandHandler : CommandHandler<DialogAggregate, DialogId, SetChatStyleCommand>
{
    public override Task ExecuteAsync(DialogAggregate aggregate, SetChatStyleCommand command, CancellationToken cancellationToken)
    {
        aggregate.SetChatStyle(command.RequestInfo, command.Owner, command.Peer, command.Style, command.Date);
        return Task.CompletedTask;
    }
}
