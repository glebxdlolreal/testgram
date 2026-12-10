using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Interfaces;

namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

/// <summary>
/// Pushes <c>updateEditChannelMessage</c> when a monoforum suggestion's <c>suggested_post</c>
/// flags (<c>accepted</c>/<c>rejected</c>/<c>schedule_date</c>) are updated server-side.
/// Delivers strictly to the topic owner and linked broadcast channel direct-messages admins so
/// private monoforum topics never leak to unrelated users.
/// See https://corefork.telegram.org/api/suggested-posts
/// </summary>
public class SuggestedPostDomainEventHandler(
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IAckCacheService ackCacheService,
    IPtsHelper ptsHelper,
    IChannelAppService channelAppService,
    IChatConverterService chatConverterService,
    IPhotoAppService photoAppService,
    IUserConverterService userConverterService,
    IMessageConverterService messageConverterService)
    : DomainEventHandlerBase(objectMessageSender, commandBus, idGenerator, ackCacheService),
        ISubscribeSynchronousTo<MessageAggregate, MessageId, MessageSuggestedPostUpdatedEvent>
{
    public async Task HandleAsync(
        IDomainEvent<MessageAggregate, MessageId, MessageSuggestedPostUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var e = domainEvent.AggregateEvent;
        var toPeer = e.MessageItem.ToPeer;
        if (toPeer.PeerType != PeerType.Channel)
        {
            return;
        }

        // Validate channel existence BEFORE allocating a channel PTS so missing channels never burn PTS.
        var monoforum = await channelAppService.GetAsync((long?)toPeer.PeerId);
        if (monoforum == null)
        {
            return;
        }

        var pts = await idGenerator.NextIdAsync(IdType.Pts, toPeer.PeerId, cancellationToken: cancellationToken);
        await ptsHelper.IncrementPtsAsync(toPeer.PeerId, pts);
        await commandBus.PublishAsync(
            new UpdatePtsCommand(PtsId.Create(toPeer.PeerId), toPeer.PeerId, 0, pts, 0, 0, e.MessageItem.MessageId),
            cancellationToken);
        var item = e.MessageItem with { SuggestedPost = e.SuggestedPost, Pts = pts };

        if (monoforum.IsMonoforum)
        {
            var topicUserId = item.SavedPeerId?.PeerType == PeerType.User ? item.SavedPeerId.PeerId : (long?)null;
            var linkedBroadcastChannel = await MonoforumAccessHelper.GetLinkedBroadcastChannelAsync(
                monoforum, channelAppService);
            var monoforumPhoto = await photoAppService.GetAsync(monoforum.PhotoId);
            var linkedPhoto = linkedBroadcastChannel != null
                ? await photoAppService.GetAsync(linkedBroadcastChannel.PhotoId)
                : null;
            TUser? topicUser = topicUserId.HasValue
                ? await userConverterService.GetUserAsync(RequestInfo.Empty, topicUserId.Value, false, false)
                : null;

            // Persist once on the monoforum pts stream so offline clients calling
            // updates.getChannelDifference recover the accepted/rejected flag update
            // (GetChannelDifferenceHandler filters TUpdateEditChannelMessage by SavedPeerId).
            var durableUpdate = new TUpdateEditChannelMessage
            {
                Message = messageConverterService.ToMessage(0, item),
                Pts = pts,
                PtsCount = 1
            };
            var durableUpdates = new TUpdates
            {
                Updates = new TVector<IUpdate>(durableUpdate),
                Users = new TVector<IUser>(),
                Chats = new TVector<IChat>(),
                Date = DateTime.UtcNow.ToTimestamp(),
                Seq = 0
            };
            await SavePushUpdatesAsync(
                toPeer.PeerId,
                durableUpdates,
                pts,
                users: topicUserId.HasValue ? [topicUserId.Value] : null,
                chats: linkedBroadcastChannel != null ? [monoforum.ChannelId, linkedBroadcastChannel.ChannelId] : [monoforum.ChannelId],
                updatesType: UpdatesType.Updates,
                messageId: item.MessageId);

            var audience = await MonoforumAccessHelper.GetTopicAudienceUserIdsAsync(monoforum, topicUserId, channelAppService);
            foreach (var userId in audience)
            {
                var req = RequestInfo.Empty with { UserId = userId };
                var update = new TUpdateEditChannelMessage
                {
                    Message = messageConverterService.ToMessage(userId, item),
                    Pts = pts,
                    PtsCount = 1
                };
                var chats = new TVector<IChat>
                {
                    chatConverterService.ToChannel(req, monoforum, monoforumPhoto, null, false)
                };
                if (linkedBroadcastChannel != null)
                {
                    chats.Add(chatConverterService.ToChannel(req, linkedBroadcastChannel, linkedPhoto, null, false));
                }

                var users = new TVector<IUser>();
                if (topicUser != null)
                {
                    users.Add(topicUser);
                }

                var updates = new TUpdates
                {
                    Updates = new TVector<IUpdate>(update),
                    Users = users,
                    Chats = chats,
                    Date = DateTime.UtcNow.ToTimestamp(),
                    Seq = 0
                };
                await PushUpdatesToPeerAsync(userId.ToUserPeer(), updates, skipSaveUpdates: true);
            }

            return;
        }

        var channelUpdate = new TUpdateEditChannelMessage
        {
            Message = messageConverterService.ToMessage(0, item),
            Pts = pts,
            PtsCount = 1
        };
        var channelUpdates = new TUpdates
        {
            Updates = new TVector<IUpdate>(channelUpdate),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp(),
            Seq = 0
        };
        await PushUpdatesToPeerAsync(toPeer, channelUpdates, pts: pts);
    }
}
