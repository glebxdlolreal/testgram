using EventFlow.Commands;

namespace MyTelegram.Domain.Aggregates.Messaging;

// Administrative recovery only. Content comes from the aggregate, never from the operator.
public sealed class IncidentMessageRestoredEvent(long evidence, Guid deletion, MessageItem item,
    List<Reaction> reactions) : AggregateEvent<MessageAggregate, MessageId>
{
    public long Evidence { get; } = evidence;
    public Guid Deletion { get; } = deletion;
    public MessageItem Item { get; } = item;
    public List<Reaction> Reactions { get; } = reactions;
}

public sealed class IncidentReplyCountRestoredEvent(long evidence, int replies)
    : AggregateEvent<MessageAggregate, MessageId>
{
    public long Evidence { get; } = evidence;
    public int Replies { get; } = replies;
}

public sealed class RestoreIncidentMessageCommand(MessageId id, int version, Guid deletion, long sender, long evidence)
    : Command<MessageAggregate, MessageId, IExecutionResult>(id)
{
    internal void Apply(MessageAggregate aggregate) =>
        aggregate.RestoreIncidentMessage(version, deletion, sender, evidence);
}

public sealed class RestoreIncidentMessageCommandHandler
    : CommandHandler<MessageAggregate, MessageId, RestoreIncidentMessageCommand>
{
    public override Task ExecuteAsync(MessageAggregate aggregate, RestoreIncidentMessageCommand command,
        CancellationToken cancellationToken)
    {
        command.Apply(aggregate);
        return Task.CompletedTask;
    }
}

public sealed class RestoreIncidentReplyCountCommand(MessageId id, int version, int previousCount, long evidence)
    : Command<MessageAggregate, MessageId, IExecutionResult>(id)
{
    internal void Apply(MessageAggregate aggregate) =>
        aggregate.RestoreIncidentReplyCount(version, previousCount, evidence);
}

public sealed class RestoreIncidentReplyCountCommandHandler
    : CommandHandler<MessageAggregate, MessageId, RestoreIncidentReplyCountCommand>
{
    public override Task ExecuteAsync(MessageAggregate aggregate, RestoreIncidentReplyCountCommand command,
        CancellationToken cancellationToken)
    {
        command.Apply(aggregate);
        return Task.CompletedTask;
    }
}

// Only a simple group text with one creation and one deletion can be re-indexed.
public sealed class RestoreIncidentIndexCommand(MessageTokenId id, long channel, int messageId,
    long sender, int date, List<string> hashtags, List<long> tokens)
    : Command<MessageTokenAggregate, MessageTokenId, IExecutionResult>(id)
{
    internal void Apply(MessageTokenAggregate aggregate)
    {
        if (aggregate.Version != 2 || aggregate.Id != MessageTokenId.Create(channel, messageId) ||
            sender <= 0 || date <= 0 || tokens.Count == 0)
            throw new InvalidOperationException("Search index no longer matches the reviewed deletion");
        aggregate.CreateMessageToken(channel, messageId, PeerType.Channel, channel, sender,
            null, null, null, MessageType.Text, false, false, date, false, hashtags, tokens);
    }
}

public sealed class RestoreIncidentIndexCommandHandler
    : CommandHandler<MessageTokenAggregate, MessageTokenId, RestoreIncidentIndexCommand>
{
    public override Task ExecuteAsync(MessageTokenAggregate aggregate, RestoreIncidentIndexCommand command,
        CancellationToken cancellationToken)
    {
        command.Apply(aggregate);
        return Task.CompletedTask;
    }
}
