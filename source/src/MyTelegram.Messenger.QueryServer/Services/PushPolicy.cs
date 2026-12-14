using MyTelegram.Domain.Aggregates.PeerNotifySetting;
using MyTelegram.Messenger.Services.Notifications;

namespace MyTelegram.Messenger.QueryServer.Services;

public sealed class PushPolicy(IQueryProcessor queries, IPeerTopicNotifySettingsStore topics) : ITransientDependency
{
    public async Task<HashSet<long>> ActiveKeysAsync(long userId) =>
        (await queries.ProcessAsync(new GetDeviceByUserIdQuery(userId))).Select(d => d.PermAuthKeyId).ToHashSet();

    internal async Task<PushPreferences> ResolveAsync(PushData data, bool incoming)
    {
        var c = data.Custom;
        var peer = c switch
        {
            { ChannelId: > 0 } => new Peer(PeerType.Channel, c.ChannelId.Value),
            { ChatId: > 0 } => new Peer(PeerType.Chat, c.ChatId.Value),
            { FromId: > 0 } => new Peer(PeerType.User, c.FromId.Value),
            _ => null
        };
        if (peer == null) return new();
        if (incoming && c!.MsgId is > 0)
        {
            var dialog = await queries.ProcessAsync(new GetDialogByIdQuery(DialogId.Create(data.UserId, peer).Value));
            if (dialog?.ReadInboxMaxId >= c.MsgId) return new(AlreadyRead: true);
        }
        var category = peer.PeerType;
        if (category == PeerType.Channel &&
            await queries.ProcessAsync(new GetChannelByIdQuery(peer.PeerId)) is { Broadcast: false })
            category = PeerType.Chat;
        var topic = c!.TopMsgId is > 0 ? await topics.GetAsync(data.UserId, peer.PeerType, peer.PeerId, c.TopMsgId.Value) : null;
        var specific = await queries.ProcessAsync(new GetPeerNotifySettingsByIdQuery(
            PeerNotifySettingsId.Create(data.UserId, peer.PeerType, peer.PeerId).Value));
        var defaults = await queries.ProcessAsync(new GetPeerNotifySettingsByIdQuery(
            PeerNotifySettingsId.Create(data.UserId, category, 0).Value));
        return new(false, topic, specific?.NotifySettings, defaults?.NotifySettings);
    }
}

internal record PushPreferences(bool AlreadyRead = false, PeerNotifySettings? Topic = null,
    PeerNotifySettings? Peer = null, PeerNotifySettings? Category = null)
{
    internal bool HidePreview => !(Topic?.ShowPreviews ?? Peer?.ShowPreviews ?? Category?.ShowPreviews ?? true);

    internal bool HideStoryAuthor => Peer?.StoriesHideSender ?? Category?.StoriesHideSender ?? false;

    internal bool Silent(int type, bool story = false)
    {
        NotificationSoundValue? Sound(PeerNotifySettings? settings) => story ? type switch
        {
            PushTokenType.Apns or PushTokenType.ApnsVoip => settings?.StoriesIosSound,
            PushTokenType.Fcm or PushTokenType.Huawei or PushTokenType.InternalPush => settings?.StoriesAndroidSound,
            _ => settings?.StoriesOtherSound
        } : type switch
        {
            PushTokenType.Apns or PushTokenType.ApnsVoip => settings?.IosSound,
            PushTokenType.Fcm or PushTokenType.Huawei or PushTokenType.InternalPush => settings?.AndroidSound,
            _ => settings?.OtherSound
        };
        if (story) return (Peer?.StoriesMuted ?? Category?.StoriesMuted ?? false) ||
            (Sound(Peer) ?? Sound(Category))?.Kind == NotificationSoundKind.None;
        return (Topic?.MuteUntil ?? Peer?.MuteUntil ?? Category?.MuteUntil ?? 0) > DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            || (Topic?.Silent ?? Peer?.Silent ?? Category?.Silent ?? false)
            || (Sound(Topic) ?? Sound(Peer) ?? Sound(Category))?.Kind == NotificationSoundKind.None;
    }
}
