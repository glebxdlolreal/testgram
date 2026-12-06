using MyTelegram.Domain.Aggregates.Dialog;
using MyTelegram.Domain.Aggregates.PeerNotifySetting;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.ActionBar;

namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

/// <summary>
/// Applies <c>globalPrivacySettings.archive_and_mute_new_noncontact_peers</c>: the first
/// message from a non-contact lands in the archive folder, muted, with <c>peerSettings.autoarchived</c> set.
/// See https://corefork.telegram.org/api/privacy and https://corefork.telegram.org/api/action-bar
/// </summary>
public class AutoArchiveNonContactDomainEventHandler(
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IAckCacheService ackCacheService,
    IPrivacyAppService privacyAppService,
    IContactAppService contactAppService,
    IUserAppService userAppService,
    IPeerSettingsStateStore peerSettingsStateStore,
    IPeerSettingsService peerSettingsService)
    : DomainEventHandlerBase(objectMessageSender, commandBus, idGenerator, ackCacheService),
        ISubscribeSynchronousTo<DialogAggregate, DialogId, InboxMessageReceivedEvent>
{
    /// <summary>Archive folder id, as used by <c>folders.editPeerFolders</c>.</summary>
    private const int ArchiveFolderId = 1;

    public async Task HandleAsync(IDomainEvent<DialogAggregate, DialogId, InboxMessageReceivedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var aggregateEvent = domainEvent.AggregateEvent;
        if (!aggregateEvent.IsNewDialog)
        {
            return;
        }

        var ownerUserId = aggregateEvent.OwnerPeerId;
        var toPeer = aggregateEvent.ToPeer;

        // Group and channel chats are out of scope: the setting only covers private chats
        // with users who are not in the recipient's contact list.
        if (toPeer.PeerType != PeerType.User || toPeer.PeerId == ownerUserId)
        {
            return;
        }

        // Service notifications and system accounts are never auto-archived.
        if (toPeer.PeerId == MyTelegramConsts.NotificationServiceUserId ||
            PeerKindHelper.IsSystemUserId(toPeer.PeerId))
        {
            return;
        }

        var globalPrivacySettings = await privacyAppService.GetGlobalPrivacySettingsAsync(ownerUserId);
        if (!(globalPrivacySettings?.ArchiveAndMuteNewNoncontactPeers ?? false))
        {
            return;
        }

        // Only skip when the sender IS in the recipient's contact list (Mutual or TargetUserIsMyContact).
        // Checking ContactOfTargetUser was inverted and allowed any stranger who added us to bypass
        // auto-archive while archiving our own one-way contacts.
        var contactType = await contactAppService.GetContactTypeAsync(ownerUserId, toPeer.PeerId);
        if (contactType is ContactType.Mutual or ContactType.TargetUserIsMyContact)
        {
            return;
        }

        var senderReadModel = await userAppService.GetAsync(toPeer.PeerId);
        if (senderReadModel == null || senderReadModel.Bot || senderReadModel.Support)
        {
            return;
        }

        await commandBus.PublishAsync(new UpdateDialogFolderCommand(
            DialogId.Create(ownerUserId, toPeer),
            aggregateEvent.RequestInfo,
            ArchiveFolderId), cancellationToken);

        await commandBus.PublishAsync(new UpdatePeerNotifySettingsCommand(
            PeerNotifySettingsId.Create(ownerUserId, toPeer.PeerType, toPeer.PeerId),
            aggregateEvent.RequestInfo,
            ownerUserId,
            toPeer.PeerType,
            toPeer.PeerId,
            showPreviews: null,
            silent: true,
            muteUntil: int.MaxValue,
            sound: string.Empty), cancellationToken);

        await peerSettingsStateStore.MarkAutoarchivedAsync(ownerUserId, toPeer, DateTime.UtcNow.ToTimestamp());
        await peerSettingsService.PushUpdateAsync(ownerUserId, toPeer);
    }
}
