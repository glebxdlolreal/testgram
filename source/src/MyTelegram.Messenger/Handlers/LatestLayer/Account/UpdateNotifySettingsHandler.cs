using MyTelegram.Converters;
using MyTelegram.Messenger.Services.Notifications;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Edits notification settings from a given user/group, from all users/all groups, or for a forum topic.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 SETTINGS_INVALID Invalid settings were provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.updateNotifySettings"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class UpdateNotifySettingsHandler(
    ICommandBus commandBus,
    IPeerHelper peerHelper,
    ILogger<UpdateNotifySettingsHandler> logger,
    IPeerTopicNotifySettingsStore? topicNotifySettingsStore = null,
    ILayeredService<IPeerNotifySettingsConverter>? layeredService = null,
    IObjectMessageSender? objectMessageSender = null)
    : RpcResultObjectHandler<RequestUpdateNotifySettings, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestUpdateNotifySettings obj)
    {
        var userId = input.UserId;

        var sound = NotificationSoundConverter.ToValue(obj.Settings.Sound);
        var (iosSound, androidSound, otherSound) =
            NotificationSoundConverter.SplitByPlatform(sound, input.DeviceType);

        var storiesSound = NotificationSoundConverter.ToValue(obj.Settings.StoriesSound);
        var (storiesIos, storiesAndroid, storiesOther) =
            NotificationSoundConverter.SplitByPlatform(storiesSound, input.DeviceType);

        if (obj.Peer is TInputNotifyForumTopic forumTopic)
        {
            if (forumTopic.TopMsgId <= 0)
            {
                RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
            }

            if (topicNotifySettingsStore == null)
            {
                RpcErrors.RpcErrors400.SettingsInvalid.ThrowRpcError();
            }

            var topicPeer = peerHelper.GetPeer(forumTopic.Peer, userId);
            var updatedSettings = await topicNotifySettingsStore!.UpsertAsync(
                userId,
                topicPeer.PeerType,
                topicPeer.PeerId,
                forumTopic.TopMsgId,
                current => new PeerNotifySettings(
                    obj.Settings.ShowPreviews ?? current.ShowPreviews,
                    obj.Settings.Silent ?? current.Silent,
                    obj.Settings.MuteUntil ?? current.MuteUntil,
                    current.Sound,
                    iosSound ?? current.IosSound,
                    androidSound ?? current.AndroidSound,
                    otherSound ?? current.OtherSound,
                    storiesIos ?? current.StoriesIosSound,
                    storiesAndroid ?? current.StoriesAndroidSound,
                    storiesOther ?? current.StoriesOtherSound,
                    obj.Settings.StoriesMuted ?? current.StoriesMuted,
                    obj.Settings.StoriesHideSender ?? current.StoriesHideSender));

            if (objectMessageSender != null && layeredService != null)
            {
                var tlSettings = layeredService.GetConverter(Layers.LayerLatest).ToPeerNotifySettings(updatedSettings);
                var updates = new TUpdates
                {
                    Updates =
                    [
                        new TUpdateNotifySettings
                        {
                            Peer = new TNotifyForumTopic
                            {
                                Peer = topicPeer.ToPeer()!,
                                TopMsgId = forumTopic.TopMsgId
                            },
                            NotifySettings = tlSettings
                        }
                    ],
                    Users = [],
                    Chats = [],
                    Date = CurrentDate,
                    Seq = 0
                };

                await objectMessageSender.PushMessageToPeerAsync(
                    userId.ToUserPeer(),
                    updates,
                    excludeAuthKeyId: input.PermAuthKeyId);
            }

            return new TBoolTrue();
        }

        var (peerType, peerId) = ResolveTarget(input, obj.Peer);

        if (sound?.Kind == NotificationSoundKind.Ringtone)
        {
            logger.LogInformation(
                "User {UserId} set the notification sound of {PeerType} {PeerId} to ringtone {RingtoneId}",
                userId, peerType, peerId, sound.RingtoneId);
        }

        var aggregateId = PeerNotifySettingsId.Create(userId, peerType, peerId);
        var command = new UpdatePeerNotifySettingsCommand(
            aggregateId,
            input.ToRequestInfo(),
            userId,
            peerType,
            peerId,
            obj.Settings.ShowPreviews,
            obj.Settings.Silent,
            obj.Settings.MuteUntil,
            string.Empty,
            iosSound,
            androidSound,
            otherSound,
            storiesIos,
            storiesAndroid,
            storiesOther,
            obj.Settings.StoriesMuted,
            obj.Settings.StoriesHideSender);

        await commandBus.PublishAsync(command);

        // Answered by OtherDomainEventHandler once the event has been applied.
        return null!;
    }

    private (PeerType PeerType, long PeerId) ResolveTarget(IRequestInput input, IInputNotifyPeer notifyPeer)
    {
        switch (notifyPeer)
        {
            case TInputNotifyPeer inputNotifyPeer:
                var peer = peerHelper.GetPeer(inputNotifyPeer.Peer, input.UserId);
                return (peer.PeerType, peer.PeerId);
            case TInputNotifyUsers:
                return (PeerType.User, 0);
            case TInputNotifyChats:
                return (PeerType.Chat, 0);
            case TInputNotifyBroadcasts:
                return (PeerType.Channel, 0);
            default:
                RpcErrors.RpcErrors400.SettingsInvalid.ThrowRpcError();
                return default;
        }
    }
}
