namespace MyTelegram.Domain.Aggregates.PeerNotifySetting;

public class PeerNotifySettingsState :
    AggregateState<PeerNotifySettingsAggregate, PeerNotifySettingsId, PeerNotifySettingsState>,
    IApply<PeerNotifySettingsUpdatedEvent>,
    IApply<PeerNotifySettingsResetEvent>
{
    public MyTelegram.PeerNotifySettings PeerNotifySettings { get; private set; } = default!;

    public void Apply(PeerNotifySettingsUpdatedEvent aggregateEvent)
    {
        PeerNotifySettings = aggregateEvent.PeerNotifySettings;
    }

    public void Apply(PeerNotifySettingsResetEvent aggregateEvent)
    {
        PeerNotifySettings = aggregateEvent.DefaultSettings;
    }

    public void LoadSnapshot(PeerNotifySettingsSnapshot snapshot)
    {
        PeerNotifySettings = snapshot.PeerNotifySettings;
    }
}
