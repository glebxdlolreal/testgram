namespace MyTelegram.ReadModel.Impl;

public class PtsForAuthKeyIdReadModel : IPtsForAuthKeyIdReadModel,
    IAmReadModelFor<PtsAggregate, PtsId, PtsForAuthKeyIdUpdatedEvent>,
    IAmReadModelFor<PtsAggregate, PtsId, QtsForAuthKeyIdUpdatedEvent>
{
    public virtual long GlobalSeqNo { get; private set; }
    public virtual string Id { get; private set; } = null!;
    public virtual long PeerId { get; private set; }
    public virtual long PermAuthKeyId { get; private set; }
    public virtual int Pts { get; private set; }
    //public int UnreadCount { get; private set; }
    public int Qts { get; private set; }

    public virtual long? Version { get; set; }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<PtsAggregate, PtsId, PtsForAuthKeyIdUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        Id = domainEvent.AggregateIdentity.Value;
        PeerId = domainEvent.AggregateEvent.PeerId;
        PermAuthKeyId = domainEvent.AggregateEvent.PermAuthKeyId;

        if (domainEvent.AggregateEvent.GlobalSeqNo > GlobalSeqNo)
        {
            GlobalSeqNo = domainEvent.AggregateEvent.GlobalSeqNo;
        }

        if (domainEvent.AggregateEvent.Pts > Pts)
        {
            Pts = domainEvent.AggregateEvent.Pts;
        }

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<PtsAggregate, PtsId, QtsForAuthKeyIdUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        Id = domainEvent.AggregateIdentity.Value;
        PeerId = domainEvent.AggregateEvent.PeerId;
        PermAuthKeyId = domainEvent.AggregateEvent.PermAuthKeyId;

        if (domainEvent.AggregateEvent.GlobalSeqNo > GlobalSeqNo)
        {
            GlobalSeqNo = domainEvent.AggregateEvent.GlobalSeqNo;
        }

        if (domainEvent.AggregateEvent.Qts > Qts)
        {
            Qts = domainEvent.AggregateEvent.Qts;
        }

        return Task.CompletedTask;
    }
}