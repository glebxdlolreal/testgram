using MyTelegram.Domain.Aggregates.Dialog;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Interfaces;

namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

/// <summary>
/// Keeps action-bar state and <c>updatePeerSettings</c> synchronized on first incoming messages
/// (recording nearby <c>geo_distance</c> and notifying the recipient) and on outgoing replies
/// (clearing suspicious/autoarchived/join-request/geo bars across all sessions).
/// See https://corefork.telegram.org/api/action-bar
/// </summary>
public sealed class PeerSettingsMessageDomainEventHandler(
    IContactAppService contactAppService,
    IGeoLocationService geoLocationService,
    IPeerSettingsStateStore stateStore,
    IPeerSettingsService peerSettingsService)
    : ISubscribeSynchronousTo<DialogAggregate, DialogId, InboxMessageReceivedEvent>,
      ISubscribeSynchronousTo<MessageAggregate, MessageId, OutboxMessageCreatedEvent>
{
    public async Task HandleAsync(
        IDomainEvent<DialogAggregate, DialogId, InboxMessageReceivedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var e = domainEvent.AggregateEvent;
        if (!e.IsNewDialog || e.ToPeer.PeerType != PeerType.User || e.ToPeer.PeerId == e.OwnerPeerId)
        {
            return;
        }

        if (PeerKindHelper.IsSystemUserId(e.ToPeer.PeerId) || PeerKindHelper.IsSystemUserId(e.OwnerPeerId))
        {
            return;
        }

        var contactType = await contactAppService.GetContactTypeAsync(e.OwnerPeerId, e.ToPeer.PeerId);
        if (contactType is ContactType.Mutual or ContactType.TargetUserIsMyContact)
        {
            return;
        }

        var now = DateTime.UtcNow.ToTimestamp();
        var distance = await geoLocationService.TryGetContactDistanceMetersAsync(
            advertisingUserId: e.OwnerPeerId,
            contactingUserId: e.ToPeer.PeerId,
            now);
        if (distance.HasValue)
        {
            await stateStore.SetGeoDistanceAsync(e.OwnerPeerId, e.ToPeer.PeerId, distance.Value, now);
        }

        await peerSettingsService.PushUpdateAsync(e.OwnerPeerId, e.ToPeer);
    }

    public async Task HandleAsync(
        IDomainEvent<MessageAggregate, MessageId, OutboxMessageCreatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var item = domainEvent.AggregateEvent.OutboxMessageItem;
        var senderId = item.SenderPeer.PeerId;
        var toPeer = item.ToPeer;

        if (toPeer.PeerType != PeerType.User || toPeer.PeerId == senderId)
        {
            return;
        }

        var state = await stateStore.GetAsync(senderId, toPeer);
        var hadVolatile = state?.Autoarchived == true || state?.GeoDistance.HasValue == true;
        if (hadVolatile)
        {
            await stateStore.ClearVolatileOnOutgoingMessageAsync(senderId, toPeer, DateTime.UtcNow.ToTimestamp());
        }

        // Only push updatePeerSettings when the outgoing message actually transitions a non-contact
        // or had volatile state (avoids redundant pushes on every message in established chats).
        var contactType = await contactAppService.GetContactTypeAsync(senderId, toPeer.PeerId);
        if (hadVolatile || contactType is not (ContactType.Mutual or ContactType.TargetUserIsMyContact))
        {
            await peerSettingsService.PushUpdateAsync(
                senderId,
                toPeer,
                layer: domainEvent.AggregateEvent.RequestInfo.Layer);
        }
    }
}
