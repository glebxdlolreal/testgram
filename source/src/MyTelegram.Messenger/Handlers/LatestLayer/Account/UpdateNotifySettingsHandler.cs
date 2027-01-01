using Microsoft.Extensions.DependencyInjection;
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
internal sealed class UpdateNotifySettingsHandler : RpcResultObjectHandler<RequestUpdateNotifySettings, IBool>
{
    private readonly ICommandBus _commandBus;
    private readonly IPeerHelper _peerHelper;
    private readonly ILogger<UpdateNotifySettingsHandler> _logger;
    private readonly IChannelAppService? _channelAppService;
    private readonly IUserAppService? _userAppService;
    private readonly IPeerTopicNotifySettingsStore? _topicNotifySettingsStore;
    private readonly ILayeredService<IPeerNotifySettingsConverter>? _layeredService;
    private readonly IObjectMessageSender? _objectMessageSender;

    [ActivatorUtilitiesConstructor]
    public UpdateNotifySettingsHandler(
        ICommandBus commandBus,
        IPeerHelper peerHelper,
        ILogger<UpdateNotifySettingsHandler> logger,
        IChannelAppService? channelAppService,
        IUserAppService? userAppService,
        IPeerTopicNotifySettingsStore? topicNotifySettingsStore = null,
        ILayeredService<IPeerNotifySettingsConverter>? layeredService = null,
        IObjectMessageSender? objectMessageSender = null)
    {
        _commandBus = commandBus;
        _peerHelper = peerHelper;
        _logger = logger;
        _channelAppService = channelAppService;
        _userAppService = userAppService;
        _topicNotifySettingsStore = topicNotifySettingsStore;
        _layeredService = layeredService;
        _objectMessageSender = objectMessageSender;
    }

    public UpdateNotifySettingsHandler(
        ICommandBus commandBus,
        IPeerHelper peerHelper,
        ILogger<UpdateNotifySettingsHandler> logger,
        IPeerTopicNotifySettingsStore? topicNotifySettingsStore = null,
        ILayeredService<IPeerNotifySettingsConverter>? layeredService = null,
        IObjectMessageSender? objectMessageSender = null)
        : this(commandBus, peerHelper, logger, null, null, topicNotifySettingsStore, layeredService, objectMessageSender)
    {
    }

    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestUpdateNotifySettings obj)
    {
        var userId = input.UserId;
        var inheritMute = obj.Peer is TInputNotifyPeer or TInputNotifyForumTopic &&
                          ResetsMuteOverride(obj.Settings);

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

            var topicPeer = _peerHelper.GetPeer(forumTopic.Peer, userId);
            if (await ValidatePeerAsync(input, topicPeer))
            {
                return null!;
            }

            if (_topicNotifySettingsStore == null)
            {
                RpcErrors.RpcErrors400.SettingsInvalid.ThrowRpcError();
            }

            var updatedSettings = await _topicNotifySettingsStore!.UpsertAsync(
                userId,
                topicPeer!.PeerType,
                topicPeer.PeerId,
                forumTopic.TopMsgId,
                current => new PeerNotifySettings(
                    obj.Settings.ShowPreviews ?? current.ShowPreviews,
                    obj.Settings.Silent ?? current.Silent,
                    inheritMute ? null : obj.Settings.MuteUntil ?? current.MuteUntil,
                    current.Sound,
                    iosSound ?? current.IosSound,
                    androidSound ?? current.AndroidSound,
                    otherSound ?? current.OtherSound,
                    storiesIos ?? current.StoriesIosSound,
                    storiesAndroid ?? current.StoriesAndroidSound,
                    storiesOther ?? current.StoriesOtherSound,
                    obj.Settings.StoriesMuted ?? current.StoriesMuted,
                    obj.Settings.StoriesHideSender ?? current.StoriesHideSender));

            if (_objectMessageSender != null && _layeredService != null)
            {
                var tlSettings = _layeredService.GetConverter(Layers.LayerLatest).ToPeerNotifySettings(updatedSettings);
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

                await _objectMessageSender.PushMessageToPeerAsync(
                    userId.ToUserPeer(),
                    updates,
                    excludeAuthKeyId: input.PermAuthKeyId);
            }

            return new TBoolTrue();
        }

        PeerType peerType;
        long peerId;
        switch (obj.Peer)
        {
            case TInputNotifyPeer inputNotifyPeer:
                var peer = _peerHelper.GetPeer(inputNotifyPeer.Peer, userId);
                if (await ValidatePeerAsync(input, peer))
                {
                    return null!;
                }

                peerType = peer!.PeerType;
                peerId = peer.PeerId;
                break;
            case TInputNotifyUsers:
                peerType = PeerType.User;
                peerId = 0;
                break;
            case TInputNotifyChats:
                peerType = PeerType.Chat;
                peerId = 0;
                break;
            case TInputNotifyBroadcasts:
                peerType = PeerType.Channel;
                peerId = 0;
                break;
            default:
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                return null!;
        }

        if (sound?.Kind == NotificationSoundKind.Ringtone)
        {
            _logger.LogInformation(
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
            obj.Settings.StoriesHideSender,
            inheritMute);

        await _commandBus.PublishAsync(command);

        // Answered by OtherDomainEventHandler once the event has been applied.
        return null!;
    }

    // Android removes notify2_ when unmuting back to the category default. Its full dialog
    // settings still include previews, silent posting and sound. An empty settings object
    // also requests defaults (e.g. TDLib). A sound-only or story-only edit is a patch.
    private static bool ResetsMuteOverride(IInputPeerNotifySettings settings) =>
        settings.MuteUntil == null && settings is
            { ShowPreviews: not null, Silent: not null, Sound: not null } or
            { ShowPreviews: null, Silent: null, Sound: null, StoriesMuted: null, StoriesHideSender: null, StoriesSound: null };

    private async Task<bool> ValidatePeerAsync(IRequestInput input, Peer? peer)
    {
        if (peer == null || peer.PeerType == PeerType.Empty || peer.PeerId == 0)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        switch (peer!.PeerType)
        {
            case PeerType.Channel:
                if (_channelAppService != null)
                {
                    var channelReadModel = await _channelAppService.GetAsync((long?)peer.PeerId);
                    if (channelReadModel == null)
                    {
                        RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                    }

                    if (await _channelAppService.SendRpcErrorIfNotChannelMemberAsync(input, channelReadModel!))
                    {
                        return true;
                    }
                }
                break;

            case PeerType.User:
                if (_userAppService != null)
                {
                    var userReadModel = await _userAppService.GetAsync((long?)peer.PeerId);
                    if (userReadModel == null)
                    {
                        RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                    }
                }
                break;
        }

        return false;
    }
}
