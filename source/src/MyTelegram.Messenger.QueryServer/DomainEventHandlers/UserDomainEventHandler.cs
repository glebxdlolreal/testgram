using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Interfaces;

namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

public class UserDomainEventHandler(
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IAckCacheService ackCacheService,
    IEventBus eventBus,
    ILogger<UserDomainEventHandler> logger,
    IPhotoAppService photoAppService,
    ILayeredService<IPhotoConverter> photoLayeredConverter,
    ILayeredService<IAuthorizationConverter> layeredAuthorizationService,
    IQueryProcessor queryProcessor,
    IEmojiStatusResolver emojiStatusResolver,
    IUserConverterService userConverterService,
    IUsernameUpdateNotifier usernameUpdateNotifier,
    IUserAppService userAppService)
    : DomainEventHandlerBase(objectMessageSender,
            commandBus,
            idGenerator,
            ackCacheService),
        ISubscribeSynchronousTo<UserAggregate, UserId, UserCreatedEvent>,
        ISubscribeSynchronousTo<UserAggregate, UserId, UserProfileUpdatedEvent>,
        ISubscribeSynchronousTo<UserAggregate, UserId, UserNameUpdatedEvent>,
        ISubscribeSynchronousTo<UserAggregate, UserId, UserProfilePhotoChangedEvent>,
        ISubscribeSynchronousTo<UserAggregate, UserId, UserProfilePhotoUploadedEvent>,
        ISubscribeSynchronousTo<UserAggregate, UserId, UserEmojiStatusUpdatedEvent>,
        ISubscribeSynchronousTo<UserAggregate, UserId, UserRecentEmojiStatusesClearedEvent>,
        ISubscribeSynchronousTo<UserAggregate, UserId, UserColorUpdatedEvent>,
        ISubscribeSynchronousTo<UserAggregate, UserId, UserPremiumStatusChangedEvent>,
        ISubscribeSynchronousTo<UserAggregate, UserId, BirthdayUpdatedEvent>,
        ISubscribeSynchronousTo<UserAggregate, UserId, PersonalChannelUpdatedEvent>,
        ISubscribeSynchronousTo<UserAggregate, UserId, UserMainProfileTabUpdatedEvent>,
        ISubscribeSynchronousTo<UserAggregate, UserId, UserContactSignUpNotificationUpdatedEvent>,
        ISubscribeSynchronousTo<UserAggregate, UserId, UserPhoneNumberChangedEvent>
{
    public async Task HandleAsync(IDomainEvent<UserAggregate, UserId, UserCreatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        logger.LogInformation(
            "User created successfully, userId: {UserId}  phoneNumber: {PhoneNumber} firstName: {FirstName} lastName: {LastName}",
            domainEvent.AggregateEvent.UserId,
            domainEvent.AggregateEvent.PhoneNumber,
            domainEvent.AggregateEvent.FirstName,
            domainEvent.AggregateEvent.LastName
        );

        var userId = domainEvent.AggregateEvent.UserId;

        await eventBus.PublishAsync(new UserSignUpSuccessIntegrationEvent(
            domainEvent.AggregateEvent.RequestInfo.AuthKeyId,
            domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId,
            userId));
        var user = await userConverterService.GetUserAsync(domainEvent.AggregateEvent.RequestInfo, userId, layer: domainEvent.AggregateEvent.RequestInfo.Layer);
        user.Self = true;
        // Fix the issue where a user is successfully created, but the ReadModel data is still being saved and hasn't finished yet.
        // When the Query server performs a query during this period, it returns an empty result, causing the client to display incorrect information.
        if (user.Deleted)
        {
            await InvalidateUserCacheAsync(userId);
            user.Deleted = false;
            user.FirstName = domainEvent.AggregateEvent.FirstName;
            user.LastName = domainEvent.AggregateEvent.LastName;
            user.Phone = domainEvent.AggregateEvent.PhoneNumber;
        }
        var r = layeredAuthorizationService.GetConverter(domainEvent.AggregateEvent.RequestInfo.Layer)
            .CreateAuthorization(user);
        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo,
            r,
            domainEvent.AggregateEvent.UserId);
    }

    public async Task HandleAsync(IDomainEvent<UserAggregate, UserId, UserNameUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var userId = domainEvent.AggregateEvent.RequestInfo.UserId;
        if (userId == 0)
        {
            return;
        }

        await InvalidateUserCacheAsync(userId);
        var user = await userConverterService.GetUserAsync(domainEvent.AggregateEvent.RequestInfo, userId, layer: domainEvent.AggregateEvent.RequestInfo.Layer);

        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, user);

        // account.updateUsername answers with the new user object to the calling session only, so
        // without this the other sessions and every contact keep the previous username.
        // See https://corefork.telegram.org/api/peers#handling-updates
        var userItem = domainEvent.AggregateEvent.UserItem;
        await usernameUpdateNotifier.NotifyUserNameChangedAsync(userId,
            domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId,
            new UserNameSnapshot(userItem.FirstName, userItem.LastName, userItem.UserName));
    }

    public async Task HandleAsync(IDomainEvent<UserAggregate, UserId, UserProfilePhotoChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var req = domainEvent.AggregateEvent.RequestInfo;
        var targetUserId = domainEvent.AggregateEvent.UserId != 0 ? domainEvent.AggregateEvent.UserId : req.UserId;
        await InvalidateUserCacheAsync(targetUserId);

        var user = await userConverterService.GetUserAsync(req, targetUserId, layer: req.Layer);
        var photoReadModel = await photoAppService.GetAsync(domainEvent.AggregateEvent.PhotoId);

        if (req.ReqMsgId != 0 && !string.IsNullOrEmpty(req.ConnectionId))
        {
            var photo = new MyTelegram.Schema.Photos.TPhoto
            {
                Photo = photoLayeredConverter.GetConverter(req.Layer).ToPhoto(photoReadModel),
                Users = [user]
            };
            await SendRpcMessageToClientAsync(req, photo);
        }

        await PushUpdateUserAsync(targetUserId, req.PermAuthKeyId, includeUser: true, cancellationToken: cancellationToken);
    }

    public async Task HandleAsync(IDomainEvent<UserAggregate, UserId, UserProfilePhotoUploadedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var req = domainEvent.AggregateEvent.RequestInfo;
        var targetUserId = domainEvent.AggregateEvent.UserId != 0 ? domainEvent.AggregateEvent.UserId : req.UserId;
        await InvalidateUserCacheAsync(targetUserId);

        var user = await userConverterService.GetUserAsync(req, targetUserId, layer: req.Layer);
        var photoReadModel = await photoAppService.GetAsync(domainEvent.AggregateEvent.PhotoId);

        if (req.ReqMsgId != 0 && !string.IsNullOrEmpty(req.ConnectionId))
        {
            var photo = new MyTelegram.Schema.Photos.TPhoto
            {
                Photo = photoLayeredConverter.GetConverter(req.Layer).ToPhoto(photoReadModel),
                Users = [user]
            };
            await SendRpcMessageToClientAsync(req, photo);
        }

        await PushUpdateUserAsync(targetUserId, req.PermAuthKeyId, includeUser: true, cancellationToken: cancellationToken);
    }

    public async Task HandleAsync(IDomainEvent<UserAggregate, UserId, UserProfileUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var e = domainEvent.AggregateEvent;
        var req = e.RequestInfo;
        var userId = e.UserId != 0 ? e.UserId : req.UserId;
        await InvalidateUserCacheAsync(userId);

        var user = await userConverterService.GetUserAsync(req, userId, layer: req.Layer);
        await SendRpcMessageToClientAsync(req, user, userId);

        // Per https://corefork.telegram.org/api/profile#name-and-bio:
        // Changing first/last name emits updateUserName; changing bio emits updateUser.
        if (e.NameChanged)
        {
            var userReadModel = await userAppService.GetAsync((long?)userId);
            await usernameUpdateNotifier.NotifyUserNameChangedAsync(
                userId,
                req.PermAuthKeyId,
                new UserNameSnapshot(e.FirstName, e.LastName, userReadModel?.UserName));
        }

        if (e.AboutChanged)
        {
            await PushUpdateUserAsync(userId, req.PermAuthKeyId, includeUser: false, cancellationToken: cancellationToken);
        }
    }

    /// <summary>
    /// Delivers <c>updateUserEmojiStatus</c> to the user's own sessions and to everyone who has them
    /// in their contact list, so a new
    /// <a href="https://corefork.telegram.org/api/emoji-status">emoji status</a> shows up without a
    /// forced refetch. The RPC result of the triggering method is sent as well.
    /// </summary>
    public async Task HandleAsync(IDomainEvent<UserAggregate, UserId, UserEmojiStatusUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var requestInfo = domainEvent.AggregateEvent.RequestInfo;
        var userId = domainEvent.AggregateEvent.UserId;
        await InvalidateUserCacheAsync(userId);

        var emojiStatus = await emojiStatusResolver.ResolveAsync(domainEvent.AggregateEvent.EmojiStatus,
            requestInfo.Layer);

        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateUserEmojiStatus
            {
                UserId = userId,
                EmojiStatus = emojiStatus ?? new TEmojiStatusEmpty()
            }),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp()
        };

        // The background expiration service publishes the same command with no client behind it, so
        // the rpc result is only sent when the change came from an actual request.
        if (!string.IsNullOrEmpty(requestInfo.ConnectionId))
        {
            await SendRpcMessageToClientAsync(requestInfo, new TBoolTrue(), userId);
        }

        await PushUpdatesToPeerAsync(new Peer(PeerType.User, userId), updates);

        // The recent list changed too, but only the owner cares about it.
        await PushUpdatesToPeerAsync(new Peer(PeerType.User, userId), new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateRecentEmojiStatuses()),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp()
        });

        var contactUserIds = await queryProcessor.ProcessAsync(
            new GetContactSelfUserIdListByTargetUserIdQuery(userId), cancellationToken);
        foreach (var contactUserId in contactUserIds.Where(p => p != userId).Distinct())
        {
            await PushUpdatesToPeerAsync(new Peer(PeerType.User, contactUserId), updates);
        }
    }

    /// <summary>
    /// Tells the user's other sessions that the recently used
    /// <a href="https://corefork.telegram.org/api/emoji-status">emoji statuses</a> were cleared.
    /// </summary>
    public async Task HandleAsync(IDomainEvent<UserAggregate, UserId, UserRecentEmojiStatusesClearedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var requestInfo = domainEvent.AggregateEvent.RequestInfo;
        var userId = domainEvent.AggregateEvent.UserId;
        await InvalidateUserCacheAsync(userId);

        await SendRpcMessageToClientAsync(requestInfo, new TBoolTrue(), userId);
        await PushUpdatesToPeerAsync(new Peer(PeerType.User, userId), new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateRecentEmojiStatuses()),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp()
        });
    }

    /// <summary>
    /// Notifies the user's sessions and contacts about a changed
    /// <a href="https://corefork.telegram.org/api/colors">peer color</a>.
    /// </summary>
    public async Task HandleAsync(IDomainEvent<UserAggregate, UserId, UserColorUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var userId = domainEvent.AggregateEvent.UserId;
        await InvalidateUserCacheAsync(userId);

        var user = await userConverterService.GetUserAsync(domainEvent.AggregateEvent.RequestInfo, userId, layer: domainEvent.AggregateEvent.RequestInfo.Layer);

        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateUser { UserId = userId }),
            Users = new TVector<IUser>(user),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp()
        };

        await PushUpdatesToPeerAsync(new Peer(PeerType.User, userId), updates);

        var contactUserIds = await queryProcessor.ProcessAsync(
            new GetContactSelfUserIdListByTargetUserIdQuery(userId), cancellationToken);
        foreach (var contactUserId in contactUserIds.Where(p => p != userId).Distinct())
        {
            await PushUpdatesToPeerAsync(new Peer(PeerType.User, contactUserId), new TUpdates
            {
                Updates = new TVector<IUpdate>(new TUpdateUser { UserId = userId }),
                Users = new TVector<IUser>(),
                Chats = new TVector<IChat>(),
                Date = DateTime.UtcNow.ToTimestamp()
            });
        }
    }

    /// <summary>
    /// Tells every session of the account that its Premium status changed.
    /// </summary>
    public async Task HandleAsync(IDomainEvent<UserAggregate, UserId, UserPremiumStatusChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var userId = domainEvent.AggregateEvent.UserId;
        await InvalidateUserCacheAsync(userId);

        var request = RequestInfo.Empty with { UserId = userId, Layer = Layers.LayerLatest };
        var user = await userConverterService.GetUserAsync(request, userId, skipPrivacy: true, layer: Layers.LayerLatest);
        user.Self = true;

        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateUser { UserId = userId }),
            Users = new TVector<IUser>(user),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp()
        };

        await PushUpdatesToPeerAsync(new Peer(PeerType.User, userId), updates);
    }

    public async Task HandleAsync(IDomainEvent<UserAggregate, UserId, BirthdayUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var userId = domainEvent.AggregateEvent.UserId;
        if (userId == 0)
        {
            return;
        }

        await InvalidateUserCacheAsync(userId);
        await PushUpdateUserAsync(userId, domainEvent.AggregateEvent.ExcludePermAuthKeyId, includeUser: false, cancellationToken: cancellationToken);
    }

    public async Task HandleAsync(IDomainEvent<UserAggregate, UserId, PersonalChannelUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var userId = domainEvent.AggregateEvent.UserId;
        if (userId == 0)
        {
            return;
        }

        await InvalidateUserCacheAsync(userId);
        await PushUpdateUserAsync(userId, domainEvent.AggregateEvent.ExcludePermAuthKeyId, includeUser: false, cancellationToken: cancellationToken);
    }

    public async Task HandleAsync(IDomainEvent<UserAggregate, UserId, UserMainProfileTabUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var req = domainEvent.AggregateEvent.RequestInfo;
        var userId = domainEvent.AggregateEvent.UserId != 0 ? domainEvent.AggregateEvent.UserId : req.UserId;
        await InvalidateUserCacheAsync(userId);

        if (req.ReqMsgId != 0 && !string.IsNullOrEmpty(req.ConnectionId))
        {
            await SendRpcMessageToClientAsync(req, new TBoolTrue(), userId);
        }

        await PushUpdateUserAsync(userId, req.PermAuthKeyId, includeUser: false, cancellationToken: cancellationToken);
    }

    public async Task HandleAsync(IDomainEvent<UserAggregate, UserId, UserContactSignUpNotificationUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var userId = domainEvent.AggregateEvent.UserId;
        if (userId > 0)
        {
            await InvalidateUserCacheAsync(userId);
        }
    }

    public async Task HandleAsync(IDomainEvent<UserAggregate, UserId, UserPhoneNumberChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var userId = domainEvent.AggregateEvent.UserId;
        if (userId > 0)
        {
            await InvalidateUserCacheAsync(userId);
        }
    }

    private async Task InvalidateUserCacheAsync(long userId)
    {
        userAppService.InvalidateCache(userId);
        await eventBus.PublishAsync(new UserCacheInvalidatedEvent(userId));
    }

    private async Task PushUpdateUserAsync(long userId, long excludePermAuthKeyId, bool includeUser,
        CancellationToken cancellationToken)
    {
        var selfUsers = new TVector<IUser>();
        if (includeUser)
        {
            var selfReq = RequestInfo.Empty with { UserId = userId, Layer = Layers.LayerLatest };
            var selfUser = await userConverterService.GetUserAsync(selfReq, userId, skipPrivacy: true, layer: Layers.LayerLatest);
            selfUser.Self = true;
            selfUsers.Add(selfUser);
        }

        var selfUpdates = new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateUser { UserId = userId }),
            Users = selfUsers,
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp()
        };

        await PushUpdatesToPeerAsync(new Peer(PeerType.User, userId), selfUpdates,
            excludeAuthKeyId: excludePermAuthKeyId != 0 ? excludePermAuthKeyId : null);

        var contactUserIds = await queryProcessor.ProcessAsync(
            new GetContactSelfUserIdListByTargetUserIdQuery(userId), cancellationToken);
        var othersUpdates = new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateUser { UserId = userId }),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp()
        };
        foreach (var contactUserId in contactUserIds.Where(p => p != userId).Distinct())
        {
            await PushUpdatesToPeerAsync(new Peer(PeerType.User, contactUserId), othersUpdates);
        }
    }
}
