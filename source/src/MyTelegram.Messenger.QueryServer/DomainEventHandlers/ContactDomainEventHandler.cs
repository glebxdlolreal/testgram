using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.ActionBar;
using TPhoto = MyTelegram.Schema.Photos.TPhoto;

namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

public class ContactDomainEventHandler(
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IAckCacheService ackCacheService,
    IUserConverterService userConverterService,
    IPhotoAppService photoAppService,
    ILayeredService<IPhotoConverter> photoLayeredService,
    IPeerSettingsService peerSettingsService,
    IPeerSettingsStateStore peerSettingsStateStore
    )
    : DomainEventHandlerBase(objectMessageSender,
            commandBus,
            idGenerator,
            ackCacheService),
        ISubscribeSynchronousTo<ContactAggregate, ContactId, ContactAddedEvent>,
        ISubscribeSynchronousTo<ContactAggregate, ContactId, ContactDeletedEvent>,
        ISubscribeSynchronousTo<ImportContactsSaga, ImportContactsSagaId, ImportContactsCompletedSagaEvent>,
        ISubscribeSynchronousTo<ContactAggregate, ContactId, ContactProfilePhotoChangedEvent>,
        ISubscribeSynchronousTo<ContactAggregate, ContactId, ContactNoteUpdatedEvent>
{
    public async Task HandleAsync(IDomainEvent<ContactAggregate, ContactId, ContactAddedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var req = domainEvent.AggregateEvent.RequestInfo;
        var targetUserId = domainEvent.AggregateEvent.TargetUserId;
        var targetPeer = new Peer(PeerType.User, targetUserId);

        var user = await userConverterService.GetUserAsync(req,
            targetUserId,
            skipSetContactProperties: false,
            skipPrivacy: false
        );
        user.Contact = true;
        user.FirstName = domainEvent.AggregateEvent.FirstName;
        user.LastName = domainEvent.AggregateEvent.LastName;

        var built = await peerSettingsService.BuildAsync(req, targetPeer);
        var users = new List<IUser> { user };
        foreach (var extra in built.Users)
        {
            if (extra is TUser tu && tu.Id != targetUserId)
            {
                users.Add(extra);
            }
        }

        var r = new TUpdates
        {
            Chats = new TVector<IChat>(built.Chats),
            Date = DateTime.UtcNow.ToTimestamp(),
            Seq = 0,
            Updates = new TVector<IUpdate>(
                new TUpdateUser { UserId = targetUserId },
                new TUpdatePeerSettings
                {
                    Peer = new TPeerUser { UserId = targetUserId },
                    Settings = built.Settings
                }),
            Users = new TVector<IUser>(users)
        };
        await SendRpcMessageToClientAsync(req, r);
        await PushMessageToPeerAsync(req.UserId.ToUserPeer(), r, excludeAuthKeyId: req.PermAuthKeyId);
        await peerSettingsService.PushUpdateAsync(targetUserId, new Peer(PeerType.User, req.UserId));
        var targetUsers = new TVector<IUser>();
        try
        {
            var adderUser = await userConverterService.GetUserAsync(
                RequestInfo.Empty,
                req.UserId,
                skipSetContactProperties: false,
                skipPrivacy: false);
            targetUsers.Add(adderUser);
        }
        catch
        {
        }

        await PushMessageToPeerAsync(targetPeer, new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateUser { UserId = req.UserId }),
            Users = targetUsers,
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp(),
            Seq = 0
        });
    }

    public async Task HandleAsync(IDomainEvent<ContactAggregate, ContactId, ContactDeletedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var req = domainEvent.AggregateEvent.RequestInfo;
        // Consolidated delete handlers (DeleteContactsHandler / DeleteByPhonesHandler) publish
        // with ReqMsgId == 0 after sending a single combined TUpdates and target notifications.
        if (req.ReqMsgId == 0)
        {
            return;
        }

        var targetUserId = domainEvent.AggregateEvent.TargetUserId;
        var targetPeer = new Peer(PeerType.User, targetUserId);

        // If we had previously added them without phone, deleting the contact cancels any pending
        // share_contact prompt on their side.
        await peerSettingsStateStore.SetShareContactPendingAsync(
            targetUserId, req.UserId, false, DateTime.UtcNow.ToTimestamp());

        var user = await userConverterService.GetUserAsync(req,
            targetUserId,
            true, false
        );

        var built = await peerSettingsService.BuildAsync(req, targetPeer);
        var users = new List<IUser> { user };
        foreach (var extra in built.Users)
        {
            if (extra is TUser tu && tu.Id != targetUserId)
            {
                users.Add(extra);
            }
        }

        var r = new TUpdates
        {
            Chats = new TVector<IChat>(built.Chats),
            Date = DateTime.UtcNow.ToTimestamp(),
            Seq = 0,
            Updates = new TVector<IUpdate>(new TUpdatePeerSettings
            {
                Peer = new TPeerUser { UserId = targetUserId },
                Settings = built.Settings
            }),
            Users = new TVector<IUser>(users)
        };
        await SendRpcMessageToClientAsync(req, r);
        await PushMessageToPeerAsync(req.UserId.ToUserPeer(), r, excludeAuthKeyId: req.PermAuthKeyId);
        await peerSettingsService.PushUpdateAsync(targetUserId, new Peer(PeerType.User, req.UserId));
    }

    public async Task HandleAsync(
        IDomainEvent<ContactAggregate, ContactId, ContactProfilePhotoChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var user = await userConverterService.GetUserAsync(domainEvent.AggregateEvent.RequestInfo,
            domainEvent.AggregateEvent.TargetUserId,
            false,
            false
        );
        var newPhotoId = domainEvent.AggregateEvent.PhotoId;
        if (newPhotoId == 0)
        {
            switch (user.Photo)
            {
                case TUserProfilePhoto userProfilePhoto:
                    newPhotoId = userProfilePhoto.PhotoId;
                    break;
            }
        }

        IPhotoReadModel? photoReadModel = null;
        if (newPhotoId != 0)
        {
            photoReadModel = await photoAppService.GetAsync(newPhotoId);
        }
        var photo = photoLayeredService.GetConverter(Layers.LayerLatest)
            .ToPhoto(photoReadModel);
        var r = new TPhoto
        {
            Users = new TVector<IUser>(user),
            Photo = photo
        };

        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, r);

        if (domainEvent.AggregateEvent.Save)
        {
            await PushMessageToPeerAsync(domainEvent.AggregateEvent.SelfUserId.ToUserPeer(), new TUpdates
            {
                Updates = new TVector<IUpdate>(new TUpdateUser { UserId = domainEvent.AggregateEvent.TargetUserId }),
                Users = new TVector<IUser>(user),
                Chats = new TVector<IChat>(),
                Date = DateTime.UtcNow.ToTimestamp(),
                Seq = 0
            }, excludeAuthKeyId: domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId);
        }
    }

    public async Task HandleAsync(
        IDomainEvent<ContactAggregate, ContactId, ContactNoteUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var req = domainEvent.AggregateEvent.RequestInfo;
        await SendRpcMessageToClientAsync(req, new TBoolTrue());
        await PushMessageToPeerAsync(domainEvent.AggregateEvent.SelfUserId.ToUserPeer(), new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateUser { UserId = domainEvent.AggregateEvent.TargetUserId }),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp(),
            Seq = 0
        }, excludeAuthKeyId: req.PermAuthKeyId);
    }

    public async Task HandleAsync(
        IDomainEvent<ImportContactsSaga, ImportContactsSagaId, ImportContactsCompletedSagaEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var req = domainEvent.AggregateEvent.RequestInfo;
        var importedContacts = domainEvent.AggregateEvent.PhoneContacts
            .Where(p => p.UserId > 0)
            .Select(p => new TImportedContact { ClientId = p.ClientId, UserId = p.UserId }).ToList();
        var userIds = importedContacts.Select(p => p.UserId).Distinct().ToList();
        var users = await userConverterService.GetUserListAsync(req,
            userIds, skipSetContactProperties: false, skipCheckPrivacy: false
        );

        foreach (var layeredUser in users)
        {
            layeredUser.Contact = true;
        }

        var r = new TImportedContacts
        {
            Imported = new TVector<IImportedContact>(importedContacts),
            PopularInvites = new TVector<IPopularContact>(),
            RetryContacts = new TVector<long>(),
            Users = new TVector<IUser>(users)
        };
        await SendRpcMessageToClientAsync(req, r);

        var updates = new List<IUpdate>();
        var extraUsers = users.Cast<IUser>().ToList();
        var seenUserIds = userIds.ToHashSet();
        foreach (var userId in userIds)
        {
            var built = await peerSettingsService.BuildAsync(req, new Peer(PeerType.User, userId));
            updates.Add(new TUpdatePeerSettings
            {
                Peer = new TPeerUser { UserId = userId },
                Settings = built.Settings
            });
            foreach (var extra in built.Users)
            {
                if (extra is TUser tu && seenUserIds.Add(tu.Id))
                {
                    extraUsers.Add(extra);
                }
            }
        }

        if (updates.Count > 0)
        {
            await PushMessageToPeerAsync(req.UserId.ToUserPeer(), new TUpdates
            {
                Updates = new TVector<IUpdate>(updates),
                Users = new TVector<IUser>(extraUsers),
                Chats = [],
                Date = DateTime.UtcNow.ToTimestamp()
            });
        }
    }
}
