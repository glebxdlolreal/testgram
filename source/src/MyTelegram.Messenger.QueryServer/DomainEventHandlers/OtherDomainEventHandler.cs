using MyTelegram.Domain.Aggregates.AppCode;
using MyTelegram.Domain.Aggregates.PeerNotifySetting;
using MyTelegram.Messenger.Extensions;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.TwoFactor;

namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

public class OtherDomainEventHandler(
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IAckCacheService ackCacheService,
    IEventBus eventBus,
    IQueryProcessor queryProcessor,
    IUserAppService userAppService,
    IUpdatesConverterService updatesConverterService,
    IUserConverterService userConverterService,
    ILayeredService<IAuthorizationConverter> layeredAuthorizationService,
    ILayeredService<IPeerNotifySettingsConverter> layeredPeerNotifySettingsService,
    ICacheManager<GlobalPrivacySettingsCacheItem> cacheManager,
    ITwoFactorService twoFactorService,
    MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard authKeyBindingGuard,
    ILogger<OtherDomainEventHandler> logger)
    : DomainEventHandlerBase(objectMessageSender,
            commandBus,
            idGenerator,
            ackCacheService),
        ISubscribeSynchronousTo<SignInSaga, SignInSagaId, SignInSuccessSagaEvent>,
        ISubscribeSynchronousTo<SignInSaga, SignInSagaId, SignUpRequiredSagaEvent>,
        ISubscribeSynchronousTo<ClearHistorySaga, ClearHistorySagaId, ClearSingleUserHistoryCompletedSagaEvent>,
        ISubscribeSynchronousTo<PeerNotifySettingsAggregate, PeerNotifySettingsId, PeerNotifySettingsUpdatedEvent>,
        ISubscribeSynchronousTo<UserAggregate, UserId, UserGlobalPrivacySettingsChangedEvent>,
        ISubscribeSynchronousTo<PinForwardedChannelMessageSaga, PinForwardedChannelMessageSagaId,
            PinChannelMessagePtsIncrementedSagaEvent>,
        //ISubscribeSynchronousTo<UpdatePinnedMessageSaga, UpdatePinnedMessageSagaId, UpdateSavedMessagesPinnedCompletedSagaEvent>,
        ISubscribeSynchronousTo<AppCodeAggregate, AppCodeId, CheckSignInCodeCompletedEvent>
{
    private readonly IObjectMessageSender _objectMessageSender = objectMessageSender;

    public async Task HandleAsync(
        IDomainEvent<ClearHistorySaga, ClearHistorySagaId, ClearSingleUserHistoryCompletedSagaEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        if (domainEvent.AggregateEvent.IsSelf)
        {
            var r = new TAffectedHistory
            {
                Pts = domainEvent.AggregateEvent.DeletedBoxItem.Pts,
                PtsCount = domainEvent.AggregateEvent.DeletedBoxItem.PtsCount,
                Offset = domainEvent.AggregateEvent.NextMaxId
            };
            await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo,
                r,
                domainEvent.AggregateEvent.RequestInfo.UserId,
                domainEvent.AggregateEvent.DeletedBoxItem.Pts
            );
        }

        var date = DateTime.UtcNow.ToTimestamp();
        var updates = updatesConverterService
            .ToDeleteMessagesUpdates(domainEvent.AggregateEvent.ToPeerType,
                domainEvent.AggregateEvent.DeletedBoxItem,
                date);
        await PushUpdatesToPeerAsync(
            new Peer(PeerType.User, domainEvent.AggregateEvent.DeletedBoxItem.OwnerPeerId),
            updates,
            excludeAuthKeyId: domainEvent.AggregateEvent.IsSelf ? domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId : null,
            pts: domainEvent.AggregateEvent.DeletedBoxItem.Pts);
    }

    public async Task HandleAsync(IDomainEvent<DeleteMessagesSaga4, DeleteMessagesSaga4Id, DeleteSelfMessagesCompletedSagaEvent> domainEvent, CancellationToken cancellationToken)
    {
        var r = new TAffectedMessages
        {
            Pts = domainEvent.AggregateEvent.Pts,
            PtsCount = domainEvent.AggregateEvent.PtsCount
        };
        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo,
            r,
            domainEvent.AggregateEvent.RequestInfo.UserId, domainEvent.AggregateEvent.Pts);

        var selfOtherDeviceUpdates = updatesConverterService.ToDeleteMessagesUpdates(PeerType.User,
            new DeletedBoxItem(domainEvent.AggregateEvent.RequestInfo.UserId, domainEvent.AggregateEvent.Pts,
                domainEvent.AggregateEvent.PtsCount, domainEvent.AggregateEvent.MessageIds),
            DateTime.UtcNow.ToTimestamp());
        await PushUpdatesToPeerAsync(domainEvent.AggregateEvent.RequestInfo.UserId.ToUserPeer(), selfOtherDeviceUpdates,
            excludeAuthKeyId: domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId,
            pts: domainEvent.AggregateEvent.Pts);
    }

    public Task HandleAsync(IDomainEvent<DeleteMessagesSaga4, DeleteMessagesSaga4Id, DeleteOtherParticipantMessagesCompletedSagaEvent> domainEvent, CancellationToken cancellationToken)
    {
        var updates = updatesConverterService.ToDeleteMessagesUpdates(PeerType.User,
            new DeletedBoxItem(domainEvent.AggregateEvent.UserId, domainEvent.AggregateEvent.Pts,
                domainEvent.AggregateEvent.PtsCount, domainEvent.AggregateEvent.MessageIds),
            DateTime.UtcNow.ToTimestamp());

        return PushUpdatesToPeerAsync(domainEvent.AggregateEvent.UserId.ToUserPeer(), updates,
            pts: domainEvent.AggregateEvent.Pts);

    }

    public async Task HandleAsync(IDomainEvent<SignInSaga, SignInSagaId, SignInSuccessSagaEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var tempAuthKeyId = domainEvent.AggregateEvent.TempAuthKeyId;
        var userId = domainEvent.AggregateEvent.UserId;
        // Check both event-sourced HasPassword and MongoDB user-password for backward compatibility with existing accounts.
        var hasPassword = domainEvent.AggregateEvent.HasPassword || await twoFactorService.HasPasswordAsync(userId);
        if (hasPassword)
            await authKeyBindingGuard.BeginPasswordLoginAsync(domainEvent.AggregateEvent.PermAuthKeyId, userId, cancellationToken);
        else
            await authKeyBindingGuard.ClaimVerifiedOwnershipAsync(domainEvent.AggregateEvent.PermAuthKeyId, userId, cancellationToken);

        await eventBus.PublishAsync(new UserSignInSuccessEvent(
                domainEvent.AggregateEvent.RequestInfo.ReqMsgId,
                tempAuthKeyId,
                domainEvent.AggregateEvent.PermAuthKeyId,
                domainEvent.AggregateEvent.UserId,
                hasPassword ? PasswordState.WaitingForVerify : PasswordState.None));
        await NotifyNewAuthorizationAsync(domainEvent.AggregateEvent);

        if (hasPassword)
        {
            await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, RpcErrors.RpcErrors401.SessionPasswordNeeded.ToRpcError());
            return;
        }

        var user = await userConverterService.GetUserAsync(domainEvent.AggregateEvent.RequestInfo, userId);
        var r = layeredAuthorizationService.GetConverter(Layers.LayerLatest)
            .CreateAuthorization(user);

        await _objectMessageSender.SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo,
            r,
            domainEvent.AggregateEvent.RequestInfo.AuthKeyId,
            domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId,
            domainEvent.AggregateEvent.UserId);
    }

    public Task HandleAsync(IDomainEvent<SignInSaga, SignInSagaId, SignUpRequiredSagaEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        return SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo,
            layeredAuthorizationService.GetConverter(Layers.LayerLatest)
                .CreateSignUpAuthorization());
    }

    //public async Task HandleAsync(
    //    IDomainEvent<UpdatePinnedMessageSaga, UpdatePinnedMessageSagaId, UpdatePinnedMessageCompletedSagaEvent> domainEvent,
    //    CancellationToken cancellationToken)
    //{
    //    var r = updatesConverterService
    //        .ToSelfUpdatePinnedMessageUpdates(domainEvent.AggregateEvent);
    //    if (domainEvent.AggregateEvent.PmOneSide || domainEvent.AggregateEvent.ShouldReplyRpcResult)
    //    {
    //        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo,
    //            r,
    //            domainEvent.AggregateEvent.SenderPeerId,
    //            domainEvent.AggregateEvent.Pts,
    //            domainEvent.AggregateEvent.ToPeer.PeerType
    //        );
    //        await PushUpdatesToPeerAsync(
    //            new Peer(PeerType.User, domainEvent.AggregateEvent.OwnerPeerId),
    //            r,
    //            pts: domainEvent.AggregateEvent.Pts);
    //    }

    //    await PushUpdatesToPeerAsync(
    //        domainEvent.AggregateEvent.ToPeer.PeerType == PeerType.Channel
    //            ? new Peer(PeerType.Channel, domainEvent.AggregateEvent.OwnerPeerId)
    //            : new Peer(PeerType.User, domainEvent.AggregateEvent.OwnerPeerId),
    //        updatesConverterService.ToUpdatePinnedMessageUpdates(domainEvent.AggregateEvent),
    //        excludeUserId: domainEvent.AggregateEvent.SenderPeerId,
    //        pts: domainEvent.AggregateEvent.Pts
    //    );
    //}

    public async Task HandleAsync(IDomainEvent<PeerNotifySettingsAggregate, PeerNotifySettingsId, PeerNotifySettingsUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        var r = new TBoolTrue();

        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, r);

        // The other sessions learn about a settings change only from this update: Telegram Android reads the
        // notify settings once and then keeps them until an updateNotifySettings arrives, so without it a
        // notification sound (or a mute) picked on one device never reaches the rest.
        // See https://corefork.telegram.org/api/ringtones#setting-notification-sounds
        var notifySettings = layeredPeerNotifySettingsService.GetConverter(Layers.LayerLatest)
            .ToPeerNotifySettings(domainEvent.AggregateEvent.PeerNotifySettings);

        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateNotifySettings
            {
                Peer = ToNotifyPeer(domainEvent.AggregateEvent.PeerType, domainEvent.AggregateEvent.PeerId),
                NotifySettings = notifySettings
            }),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp()
        };

        // Excluded by permanent auth key id, not the temporary one the request arrived on: with PFS those
        // differ, and the writing session already has the RPC result.
        await _objectMessageSender.PushMessageToPeerAsync(
            new Peer(PeerType.User, domainEvent.AggregateEvent.OwnerPeerId),
            updates,
            excludeAuthKeyId: domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId);
    }

    /// <summary>
    /// The settings row addresses either one peer or a whole category, which is stored as that category's
    /// peer type with no peer id — the same convention <c>account.getNotifySettings</c> reads.
    /// </summary>
    private static INotifyPeer ToNotifyPeer(PeerType peerType, long peerId)
    {
        if (peerId != 0)
        {
            return new TNotifyPeer { Peer = new Peer(peerType, peerId).ToPeer()! };
        }

        return peerType switch
        {
            PeerType.Chat => new TNotifyChats(),
            PeerType.Channel => new TNotifyBroadcasts(),
            _ => new TNotifyUsers()
        };
    }

    public Task HandleAsync(IDomainEvent<UserAggregate, UserId, UserGlobalPrivacySettingsChangedEvent> domainEvent, CancellationToken cancellationToken)
    {
        return cacheManager.SetAsync(
            GlobalPrivacySettingsCacheItem.GetCacheKey(domainEvent.AggregateEvent.RequestInfo.UserId),
            new GlobalPrivacySettingsCacheItem(domainEvent.AggregateEvent.GlobalPrivacySettings.ArchiveAndMuteNewNoncontactPeers,
                domainEvent.AggregateEvent.GlobalPrivacySettings.KeepArchivedUnmuted,
                domainEvent.AggregateEvent.GlobalPrivacySettings.KeepArchivedFolders,
                domainEvent.AggregateEvent.GlobalPrivacySettings.HideReadMarks,
                domainEvent.AggregateEvent.GlobalPrivacySettings.NewNoncontactPeersRequirePremium,
                domainEvent.AggregateEvent.GlobalPrivacySettings.NoncontactPeersPaidStars
                )
        );
    }

    public async Task HandleAsync(IDomainEvent<DeleteMessagesSaga4, DeleteMessagesSaga4Id, DeleteSelfHistoryCompletedSagaEvent> domainEvent, CancellationToken cancellationToken)
    {
        var r = new TAffectedHistory
        {
            Pts = domainEvent.AggregateEvent.Pts,
            PtsCount = domainEvent.AggregateEvent.PtsCount,
            Offset = domainEvent.AggregateEvent.Offset
        };
        await SendRpcMessageToClientAsync(
            domainEvent.AggregateEvent.RequestInfo,
            r,
            domainEvent.AggregateEvent.RequestInfo.UserId,
            domainEvent.AggregateEvent.Pts);
        var selfOtherDeviceUpdates = updatesConverterService.ToDeleteMessagesUpdates(PeerType.User,
            new DeletedBoxItem(domainEvent.AggregateEvent.RequestInfo.UserId, domainEvent.AggregateEvent.Pts,
                domainEvent.AggregateEvent.PtsCount, domainEvent.AggregateEvent.MessageIds),
            DateTime.UtcNow.ToTimestamp());

        await PushUpdatesToPeerAsync(domainEvent.AggregateEvent.RequestInfo.UserId.ToUserPeer(), selfOtherDeviceUpdates,
            excludeAuthKeyId: domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId,
            pts: domainEvent.AggregateEvent.Pts);
    }

    public Task HandleAsync(IDomainEvent<DeleteMessagesSaga4, DeleteMessagesSaga4Id, DeleteOtherParticipantHistoryCompletedSagaEvent> domainEvent, CancellationToken cancellationToken)
    {
        var updates = updatesConverterService.ToDeleteMessagesUpdates(PeerType.User,
            new DeletedBoxItem(domainEvent.AggregateEvent.UserId, domainEvent.AggregateEvent.Pts,
                domainEvent.AggregateEvent.PtsCount, domainEvent.AggregateEvent.MessageIds),
            DateTime.UtcNow.ToTimestamp());
        return PushUpdatesToPeerAsync(domainEvent.AggregateEvent.UserId.ToUserPeer(), updates,
            pts: domainEvent.AggregateEvent.Pts);
    }

    public Task HandleAsync(IDomainEvent<PinForwardedChannelMessageSaga, PinForwardedChannelMessageSagaId, PinChannelMessagePtsIncrementedSagaEvent> domainEvent, CancellationToken cancellationToken)
    {
        var updateShort = new TUpdateShort
        {
            Update = new TUpdatePinnedChannelMessages
            {
                ChannelId = domainEvent.AggregateEvent.ChannelId,
                Messages = [domainEvent.AggregateEvent.MessageId],
                Pinned = true,
                Pts = domainEvent.AggregateEvent.Pts,
                PtsCount = 1
            },
            Date = DateTime.UtcNow.ToTimestamp(),
        };

        return PushMessageToPeerAsync(
            domainEvent.AggregateEvent.ChannelId.ToChannelPeer(),
            updateShort,
            pts: domainEvent.AggregateEvent.Pts);
    }

    //public async Task HandleAsync(IDomainEvent<UpdatePinnedMessageSaga, UpdatePinnedMessageSagaId, UpdateSavedMessagesPinnedCompletedSagaEvent> domainEvent, CancellationToken cancellationToken)
    //{
    //    var updatePinnedMessages = new TUpdatePinnedMessages
    //    {
    //        Pinned = domainEvent.AggregateEvent.Pinned,
    //        Peer = new TPeerUser
    //        {
    //            UserId = domainEvent.AggregateEvent.RequestInfo.UserId
    //        },
    //        Messages = new TVector<int>(domainEvent.AggregateEvent.MessageIds),
    //        Pts = domainEvent.AggregateEvent.Pts,
    //        PtsCount = 1
    //    };
    //    var updates = new TUpdates
    //    {
    //        Updates = new TVector<IUpdate>(updatePinnedMessages),
    //        Users = new(),
    //        Chats = new(),
    //        Date = DateTime.UtcNow.ToTimestamp(),
    //    };
    //    await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, updates,
    //        pts: domainEvent.AggregateEvent.Pts);

    //    await PushUpdatesToPeerAsync(domainEvent.AggregateEvent.RequestInfo.UserId.ToUserPeer(), updates,
    //        domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId, pts: domainEvent.AggregateEvent.Pts);

    //}

    private async Task NotifyNewAuthorizationAsync(SignInSuccessSagaEvent aggregateEvent)
    {
        var deviceReadModel =
            await queryProcessor.ProcessAsync(new GetDeviceByAuthKeyIdQuery(aggregateEvent.PermAuthKeyId));
        var minDate = DateTime.UtcNow.AddMinutes(-5).ToTimestamp();
        if (deviceReadModel != null && deviceReadModel.DateCreated > minDate)
        {
            var userReadModel = await userAppService.GetAsync(aggregateEvent.UserId);
            var date = DateTimeOffset.FromUnixTimeSeconds(deviceReadModel.DateCreated).DateTime;
            var now = DateTime.UtcNow.ToTimestamp();
            var updateNewAuthorization = new TUpdateNewAuthorization
            {
                Unconfirmed = true,
                Hash = deviceReadModel.Hash,
                Date = deviceReadModel.DateCreated,
                Device = $"{deviceReadModel.LangPack}, {deviceReadModel.AppVersion}, {deviceReadModel.DeviceModel}, {deviceReadModel.SystemVersion}",
                Location = "-",// TODO: new device location
            };

            var message = $$"""
                            New login. Dear {{userReadModel.FirstName}} {{userReadModel.LastName}}, we detected a login into your account from a new device on {{date:d}} at {{date:HH:mm:ss}} UTC.
                            
                            Device: {{deviceReadModel.LangPack}}, {{deviceReadModel.AppName}}, {{deviceReadModel.DeviceModel}}, {{aggregateEvent.RequestInfo.DeviceType}}, {{deviceReadModel.SystemVersion}}
                            Location: -
                            
                            If this wasn't you, you can terminate that session in Settings > Devices (or Privacy & Security > Active Sessions).
                            
                            If you think that somebody logged in to your account against your will, you can enable Two-Step Verification in Privacy and Security settings."
                            """;
            var entities = new List<IMessageEntity>();
            var bold1 = message.CreateMessageEntityBold("New login.");
            var bold2 = message.CreateMessageEntityBold("Settings > Devices");
            var bold3 = message.CreateMessageEntityBold("Privacy & Security > Active Sessions");
            var bold4 = message.CreateMessageEntityBold("Two-Step Verification");

            void AddEntity(IMessageEntity? messageEntity)
            {
                if (messageEntity != null)
                {
                    entities.Add(messageEntity);
                }
            }

            AddEntity(bold1);
            AddEntity(bold2);
            AddEntity(bold3);
            AddEntity(bold4);

            var updateServiceNotification = new TUpdateServiceNotification
            {
                InboxDate = now,
                Type = "NewAuthorization",
                Message = message,
                Media = new TMessageMediaEmpty(),
                Entities = [.. entities]
            };

            var updates = new TUpdates
            {
                Updates = [updateNewAuthorization, updateServiceNotification],
                Chats = [],
                Users = [],
                Date = now,
            };
            await PushUpdatesToPeerAsync(aggregateEvent.UserId.ToUserPeer(), updates, excludeAuthKeyId: aggregateEvent.PermAuthKeyId);
        }
    }

    public async Task HandleAsync(IDomainEvent<AppCodeAggregate, AppCodeId, CheckSignInCodeCompletedEvent> domainEvent, CancellationToken cancellationToken)
    {
        if (!domainEvent.AggregateEvent.IsCodeValid)
        {
            logger.LogWarning("Invalid phone code: {@Request}", domainEvent.AggregateEvent.RequestInfo);
            await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo,
                RpcErrors.RpcErrors400.PhoneCodeInvalid.ToRpcError());
        }
    }
}
