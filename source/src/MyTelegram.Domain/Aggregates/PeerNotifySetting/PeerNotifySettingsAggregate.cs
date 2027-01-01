namespace MyTelegram.Domain.Aggregates.PeerNotifySetting;

[EnableAutoGeneration]
public class PeerNotifySettingsAggregate : SnapshotAggregateRoot<PeerNotifySettingsAggregate, PeerNotifySettingsId,
    PeerNotifySettingsSnapshot>
{
    private readonly PeerNotifySettingsState _state = new();

    public PeerNotifySettingsAggregate(PeerNotifySettingsId id) : base(id, SnapshotEveryFewVersionsStrategy.Default)
    {
        Register(_state);
    }

    /// <summary>
    /// Merge partial edits without losing the sound or mute. A reset removes the mute override
    /// (inherit from the category); an explicit zero instead enables notifications even in a muted category.
    /// See https://corefork.telegram.org/api/ringtones#setting-notification-sounds
    /// </summary>
    public void UpdatePeerNotifySettings(RequestInfo requestInfo,
        long ownerPeerId,
        PeerType peerType,
        long peerId,
        bool? showPreviews,
        bool? silent,
        int? muteUntil,
        string? sound,
        NotificationSoundValue? iosSound = null,
        NotificationSoundValue? androidSound = null,
        NotificationSoundValue? otherSound = null,
        NotificationSoundValue? storiesIosSound = null,
        NotificationSoundValue? storiesAndroidSound = null,
        NotificationSoundValue? storiesOtherSound = null,
        bool? storiesMuted = null,
        bool? storiesHideSender = null,
        bool inheritMute = false)
    {
        var current = _state.PeerNotifySettings ?? PeerNotifySettings.DefaultSettings;

        var peerNotifySettings = new PeerNotifySettings(
            showPreviews ?? current.ShowPreviews,
            silent ?? current.Silent,
            inheritMute ? null : muteUntil ?? current.MuteUntil,
            string.IsNullOrEmpty(sound) ? current.Sound : sound,
            iosSound ?? current.IosSound,
            androidSound ?? current.AndroidSound,
            otherSound ?? current.OtherSound,
            storiesIosSound ?? current.StoriesIosSound,
            storiesAndroidSound ?? current.StoriesAndroidSound,
            storiesOtherSound ?? current.StoriesOtherSound,
            storiesMuted ?? current.StoriesMuted,
            storiesHideSender ?? current.StoriesHideSender);

        Emit(new PeerNotifySettingsUpdatedEvent(requestInfo,
            ownerPeerId,
            peerType,
            peerId,
            peerNotifySettings));
    }

    public void ResetPeerNotifySettings(
        long ownerPeerId,
        PeerType peerType,
        long peerId)
    {
        Emit(new PeerNotifySettingsResetEvent(
            ownerPeerId,
            peerType,
            peerId,
            PeerNotifySettings.DefaultSettings));
    }

    protected override Task<PeerNotifySettingsSnapshot> CreateSnapshotAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(new PeerNotifySettingsSnapshot(_state.PeerNotifySettings));
    }

    protected override Task LoadSnapshotAsync(PeerNotifySettingsSnapshot snapshot,
        ISnapshotMetadata metadata,
        CancellationToken cancellationToken)
    {
        _state.LoadSnapshot(snapshot);
        return Task.CompletedTask;
    }
}