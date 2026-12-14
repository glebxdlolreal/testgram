using EventFlow.Queries;
using Microsoft.Extensions.Options;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.PushDevice;
using MyTelegram.Messenger;
using MyTelegram.Messenger.QueryServer.BackgroundServices;
using MyTelegram.Messenger.QueryServer.Services;
using MyTelegram.Messenger.Services.Notifications;
using MyTelegram.Messenger.Services.Push;
using MyTelegram.Queries;
using MyTelegram.ReadModel;

namespace MyTelegram.Messenger.QueryServer.EventHandlers;

/// <summary>
/// Consumes <see cref="LayeredPushMessageCreatedIntegrationEvent"/> and delivers the embedded
/// <see cref="PushData"/> as a real PUSH notification to every registered device of the target
/// user, decryptable by official clients per <see href="https://corefork.telegram.org/api/push-updates">PUSH updates</see>.
/// A token belongs to one authenticated account. A type 7 socket shares the main
/// connection's key and is therefore eligible even while that key appears online.
/// </summary>
public class PushNotificationEventHandler(
    IQueryProcessor queryProcessor,
    IPushDispatcher dispatcher,
    IPushOnlineFilter onlineFilter,
    IDeviceLockStore deviceLockStore,
    ICommandBus commandBus,
    IMtpHelper mtpHelper,
    IAuthKeyIdHelper authKeyIdHelper,
    IOptions<MyTelegramMessengerServerOptions> options,
    ILogger<PushNotificationEventHandler> logger,
    IReactionsNotifySettingsStore? reactionsNotifySettingsStore = null,
    IPushNotificationBackgroundQueue? backgroundQueue = null,
    PushPolicy? policy = null, ChannelWatchNotifier? watches = null)
    : IEventHandler<LayeredPushMessageCreatedIntegrationEvent>, IEventHandler<PushNotificationCreatedEvent>, ITransientDependency
{
    /// <summary>
    /// loc_key prefixes that denote an incoming-message notification carrying message text in
    /// <c>loc_args</c>. When the device is locked these are rewritten to <c>LOCKED_MESSAGE</c>.
    /// </summary>
    private static readonly string[] NewMessageLocKeyPrefixes = ["MESSAGE_", "CHAT_MESSAGE_", "CHANNEL_MESSAGE_"];

    // session-server can resolve channel recipients. Only accept addressed channel events
    // here, as personal and explicitly targeted updates already reach our other subscription.
    public Task HandleEventAsync(PushNotificationCreatedEvent notification)
    {
        var push = notification.Data;
        if (push.UserId <= 0 || push.Custom?.ChannelId is not > 0) return Task.CompletedTask;
        return HandleEventAsync(new LayeredPushMessageCreatedIntegrationEvent(PeerType.User, push.UserId,
            ReadOnlyMemory<byte>.Empty, null, null, push.UserId, null, 0, null, push, null));
    }

    public async Task HandleEventAsync(LayeredPushMessageCreatedIntegrationEvent eventData)
    {
        if (watches != null) await watches.NotifyAsync(eventData);
        var cfg = options.Value.Push;
        if (!cfg.Enabled || eventData.PushData is null)
        {
            return;
        }

        if (backgroundQueue != null)
        {
            if (backgroundQueue.TryEnqueue(eventData)) return;
            PushHttp.Overflows.Add(1);
        }

        await DeliverAsync(eventData);
    }

    public async Task DeliverAsync(LayeredPushMessageCreatedIntegrationEvent eventData)
    {
        var cfg = options.Value.Push;
        if (!cfg.Enabled || eventData.PushData is null)
        {
            return;
        }

        var recipientUserId = ResolveUserId(eventData);
        if (recipientUserId == 0 || eventData.ExcludeUserId == recipientUserId || eventData.ExcludeUserIds?.Contains(recipientUserId) == true)
        {
            return;
        }

        var hideReaction = false;
        var silentReaction = false;
        // Respect per-user reaction notification settings (account.setReactionsNotifySettings).
        if (reactionsNotifySettingsStore is not null && !string.IsNullOrEmpty(eventData.PushData.LocKey))
        {
            var isStoryReaction = eventData.PushData.LocKey.StartsWith("REACT_STORY", StringComparison.Ordinal);
            var isMessageReaction = !isStoryReaction && eventData.PushData.LocKey != PushNotificationTypes.ReadReaction &&
                                    eventData.PushData.LocKey.Contains("REACT", StringComparison.OrdinalIgnoreCase);
            if (isStoryReaction || isMessageReaction)
            {
                try
                {
                    var rxSettings = await reactionsNotifySettingsStore.GetAsync(recipientUserId);
                    var allowedFrom = isStoryReaction ? rxSettings.StoriesNotifyFrom : rxSettings.MessagesNotifyFrom;
                    if (allowedFrom is not ("All" or "Contacts")) return;
                    if (allowedFrom == "Contacts")
                    {
                        var actor = eventData.PushData.Custom?.ChatFromId ?? eventData.PushData.Custom?.FromId;
                        if (actor is not > 0 || !(await queryProcessor.ProcessAsync(
                                new GetContactUserIdListByTargetUserIdListQuery(recipientUserId, [actor.Value]))).Contains(actor.Value))
                            return;
                    }
                    hideReaction = !rxSettings.ShowPreviews;
                    silentReaction = rxSettings.SoundType == "None";
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to read reactions notify settings for user {UserId}", recipientUserId);
                    return;
                }
            }
        }

        IReadOnlyCollection<IPushDeviceReadModel> devices;
        try
        {
            devices = await queryProcessor.ProcessAsync(new GetPushDevicesForRecipientQuery(recipientUserId));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load push devices for user {UserId}", recipientUserId);
            return;
        }

        if (devices is null || devices.Count == 0)
        {
            return;
        }

        // Stamp the recipient account into user_id (Req 4.7, 10.1).
        var pushData = eventData.PushData with { UserId = recipientUserId };
        var isNewMessage = IsNewMessageNotification(pushData.LocKey);

        var story = pushData.LocKey == PushNotificationTypes.StoryNotext;
        var sensitive = story || isNewMessage || pushData.LocKey.Contains("REACT_", StringComparison.Ordinal);
        var active = policy == null ? null : await policy.ActiveKeysAsync(recipientUserId);
        var preferences = sensitive && policy != null ? await policy.ResolveAsync(pushData, isNewMessage) : new PushPreferences();
        if (preferences.AlreadyRead)
        {
            PushHttp.Skips.Add(1);
            return;
        }
        // Deduplicate by Token: never send more than one push per unique device token (Req 10.3).
        var sentTokens = new HashSet<string>(StringComparer.Ordinal);

        foreach (var device in devices)
        {
            // Don't push back to the device that originated the action (Req 7.3).
            if (eventData.ExcludeAuthKeyId.HasValue && eventData.ExcludeAuthKeyId.Value == device.PermAuthKeyId)
            {
                continue;
            }

            // A device-targeted update must not notify the recipient's other devices. Secret chats are
            // bound to one Authorization_Key, so the other devices hold no key for the chat: a push there
            // is undismissable noise and leaks the chat's existence and timing.
            if (eventData.OnlySendToThisAuthKeyId.HasValue &&
                eventData.OnlySendToThisAuthKeyId.Value != device.PermAuthKeyId)
            {
                continue;
            }

            try
            {
                if (device.UserId != recipientUserId || active?.Contains(device.PermAuthKeyId) == false ||
                    (device.TokenType == PushTokenType.ApnsVoip && pushData.Custom?.CallId == null) ||
                    (device.TokenType != PushTokenType.InternalPush && await onlineFilter.IsOnlineAsync(device.PermAuthKeyId)))
                {
                    PushHttp.Skips.Add(1);
                    continue;
                }
                var isSilent = string.IsNullOrEmpty(pushData.Sound) || pushData.Custom?.Silent == true ||
                               silentReaction || preferences.Silent(device.TokenType, story);
                if (device.NoMuted && isSilent && sensitive || string.IsNullOrEmpty(device.Token) || !sentTokens.Add(device.Token))
                {
                    PushHttp.Skips.Add(1);
                    continue;
                }
                var deviceData = isSilent ? pushData with { Sound = null,
                    Custom = pushData.Custom is { } custom ? custom with { Silent = true } : null } : pushData;
                if (story && (preferences.HideStoryAuthor || preferences.HidePreview || await deviceLockStore.IsLockedAsync(device.PermAuthKeyId)))
                {
                    deviceData = deviceData with { LocKey = PushNotificationTypes.StoryHiddenAuthor, LocArgs = [], Custom = null };
                }
                else if (sensitive && (hideReaction || preferences.HidePreview || await deviceLockStore.IsLockedAsync(device.PermAuthKeyId)))
                {
                    deviceData = deviceData with
                    {
                        LocKey = PushNotificationTypes.LockedMessage,
                        LocArgs = [],
                        Custom = deviceData.Custom is { } c ? c with { Attachb64 = null, Updates = null } : null
                    };
                }
                var payload = device.TokenType is PushTokenType.InternalPush or PushTokenType.SimplePush ? string.Empty :
                    device.TokenType == PushTokenType.WebPush ? PushPayloadEncryptor.BuildJson(deviceData) :
                    PushPayloadEncryptor.EncryptForDevice(device.Secret, deviceData, mtpHelper, authKeyIdHelper);
                var outcome = await dispatcher.SendAsync(device, payload, isSilent);

                PushHttp.Outcomes.Add(1, new KeyValuePair<string, object?>("outcome", outcome.ToString()));
                if (outcome == PushSendOutcome.TokenInvalidated)
                {
                    // The provider reported the token as no longer valid (APNs 410, FCM 404
                    // UNREGISTERED). Remove the stale device (Req 3.4).
                    await UnregisterStaleDeviceAsync(device);
                    logger.LogInformation("Push token invalidated, device unregistered: user={UserId} type={TokenType}",
                        recipientUserId, device.TokenType);
                }
                else
                {
                    logger.LogInformation("Push outcome: user={UserId} type={TokenType} locKey={LocKey} outcome={Outcome}",
                        recipientUserId, device.TokenType, deviceData.LocKey, outcome);
                }
            }
            catch (Exception)
            {
                // Fault isolation (Req 12.1): a failure on one device must not stop delivery to the
                // remaining devices of the same recipient.
                PushHttp.Outcomes.Add(1, new KeyValuePair<string, object?>("outcome", "Exception"));
                logger.LogWarning("Push delivery failed: user={UserId} type={TokenType} locKey={LocKey}",
                    recipientUserId, device.TokenType, pushData.LocKey);
            }
        }
    }

    private async Task UnregisterStaleDeviceAsync(IPushDeviceReadModel device)
    {
        var otherUids = device.OtherUids is { Count: > 0 }
            ? new List<long>(device.OtherUids)
            : new List<long>();

        var command = new UnRegisterDeviceCommand(
            PushDeviceId.Create(device.Token, device.UserId),
            RequestInfo.Empty with { UserId = device.UserId, PermAuthKeyId = device.PermAuthKeyId },
            device.TokenType,
            device.Token,
            otherUids);

        await commandBus.PublishAsync(command, CancellationToken.None);
    }

    private static bool IsNewMessageNotification(string locKey)
    {
        if (string.IsNullOrEmpty(locKey))
        {
            return false;
        }

        // MESSAGE_DELETED is a service/cancel notification, not an incoming message.
        if (locKey == PushNotificationTypes.MessageDeleted)
        {
            return false;
        }

        foreach (var prefix in NewMessageLocKeyPrefixes)
        {
            if (locKey.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static long ResolveUserId(LayeredPushMessageCreatedIntegrationEvent eventData)
    {
        // PushData.UserId is set when the producer already knew the recipient. Otherwise infer it
        // from the peer (User peer => that user; Chat/Channel => use OnlySendToUserId which the
        // producer passes for single-member pushes).
        if (eventData.PushData!.UserId != 0)
        {
            return eventData.PushData.UserId;
        }

        if (eventData.PeerType == PeerType.User)
        {
            return eventData.PeerId;
        }

        return eventData.OnlySendToUserId ?? 0;
    }
}
