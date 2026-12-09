namespace MyTelegram.ReadModel.Impl;

public class PeerNotifySettingsReadModel : IPeerNotifySettingsReadModel,
    IAmReadModelFor<PeerNotifySettingsAggregate, PeerNotifySettingsId, PeerNotifySettingsUpdatedEvent>,
    IAmReadModelFor<PeerNotifySettingsAggregate, PeerNotifySettingsId, PeerNotifySettingsResetEvent>
{
    public virtual string Id { get; private set; } = null!;
    public virtual PeerNotifySettings NotifySettings { get; protected set; } = null!;
    public virtual long OwnerPeerId { get; private set; }
    public virtual long PeerId { get; private set; }
    public virtual PeerType PeerType { get; private set; }
    public virtual long? Version { get; set; }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<PeerNotifySettingsAggregate, PeerNotifySettingsId, PeerNotifySettingsUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        Id = domainEvent.AggregateIdentity.Value;
        OwnerPeerId = domainEvent.AggregateEvent.OwnerPeerId;
        PeerType = domainEvent.AggregateEvent.PeerType;
        PeerId = domainEvent.AggregateEvent.PeerId;
        NotifySettings = domainEvent.AggregateEvent.PeerNotifySettings;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<PeerNotifySettingsAggregate, PeerNotifySettingsId, PeerNotifySettingsResetEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        Id = domainEvent.AggregateIdentity.Value;
        OwnerPeerId = domainEvent.AggregateEvent.OwnerPeerId;
        PeerType = domainEvent.AggregateEvent.PeerType;
        PeerId = domainEvent.AggregateEvent.PeerId;
        NotifySettings = domainEvent.AggregateEvent.DefaultSettings;
        return Task.CompletedTask;
    }
}
