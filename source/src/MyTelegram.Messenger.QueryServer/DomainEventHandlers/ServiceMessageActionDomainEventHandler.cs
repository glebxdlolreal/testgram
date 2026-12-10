using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Interfaces;

namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

/// <summary>
/// Pushes a server side change of a service message action (a gift that was saved, converted or
/// upgraded, a purchase offer that was accepted or declined) as an edit of that message.
/// </summary>
/// <remarks>
/// <c>edit_date</c> is left untouched: the author did not edit anything, so no client may label the
/// message "edited". Each side of a private chat owns its own copy and the publisher sends one
/// command per copy, so only the owner of the copy this event was raised for is notified.
/// Same arrangement as <see cref="InvoiceReceiptDomainEventHandler"/>.
/// See https://corefork.telegram.org/api/gifts
/// </remarks>
public class ServiceMessageActionDomainEventHandler(
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IAckCacheService ackCacheService,
    IPtsHelper ptsHelper,
    IMessageConverterService messageConverterService)
    : DomainEventHandlerBase(objectMessageSender, commandBus, idGenerator, ackCacheService),
        ISubscribeSynchronousTo<MessageAggregate, MessageId, MessageServiceActionUpdatedEvent>
{
    public async Task HandleAsync(
        IDomainEvent<MessageAggregate, MessageId, MessageServiceActionUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var e = domainEvent.AggregateEvent;
        var ownerPeer = e.MessageItem.OwnerPeer;
        var toPeer = e.MessageItem.ToPeer;
        var isChannel = toPeer.PeerType == PeerType.Channel;
        var ptsOwnerId = isChannel ? toPeer.PeerId : ownerPeer.PeerId;
        var pts = await idGenerator.NextIdAsync(IdType.Pts, ptsOwnerId, cancellationToken: cancellationToken);
        await ptsHelper.IncrementPtsAsync(ptsOwnerId, pts);
        await commandBus.PublishAsync(
            new UpdatePtsCommand(PtsId.Create(ptsOwnerId), ptsOwnerId, 0, pts, 0, 0, e.MessageItem.MessageId),
            cancellationToken);
        var item = e.MessageItem with { MessageAction = e.MessageAction, Pts = pts };

        IUpdate update = isChannel
            ? new TUpdateEditChannelMessage { Message = messageConverterService.ToMessage(0, item), Pts = pts, PtsCount = 1 }
            : new TUpdateEditMessage { Message = messageConverterService.ToMessage(ownerPeer.PeerId, item), Pts = pts, PtsCount = 1 };

        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(update),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp(),
            Seq = 0
        };

        await PushUpdatesToPeerAsync(isChannel ? toPeer : ownerPeer, updates, pts: pts);
    }
}
