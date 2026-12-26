using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.Scheduled;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Delete scheduled messages
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 403 MESSAGE_DELETE_FORBIDDEN You can't delete one of the messages you tried to delete, most likely because it is a service message.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.deleteScheduledMessages"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class DeleteScheduledMessagesHandler(
    IPeerHelper peerHelper,
    IScheduledMessageStore scheduledMessageStore,
    IObjectMessageSender objectMessageSender,
    IMongoDatabase mongoDatabase,
    IMessageAppService messageAppService,
    IQueryProcessor queryProcessor)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestDeleteScheduledMessages, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(IRequestInput input,
        MyTelegram.Schema.Messages.RequestDeleteScheduledMessages obj)
    {
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var sharedQueue = await scheduledMessageStore.CheckQueueAccessAsync(peer, input.UserId);
        var requestedIds = obj.Id.Distinct().ToList();
        var documents = await scheduledMessageStore.GetQueueAsync(peer, input.UserId, sharedQueue, requestedIds);

        // Deleting an entry that already left the queue (it fired a moment ago, or another session
        // removed it) is not an error: the client only has to learn that it is gone.
        if (documents.Count == 0)
            return scheduledMessageStore.BuildDeleteScheduledUpdates(peer, requestedIds);

        await using var claim = await scheduledMessageStore.ClaimForUpdateAsync(documents);
        documents = claim.Documents;
        await scheduledMessageStore.DeleteAsync(documents);

        // If any deleted scheduled post in a broadcast channel was a paid suggested post, refund
        // the payer from escrow immediately and emit messageActionSuggestedPostRefund.
        if (peer.PeerType == PeerType.Channel &&
            documents.Any(d => d.Item.PaidSuggestedPostStars || d.Item.PaidSuggestedPostTon))
        {
            var paidScheduledIds = documents
                .Where(d => d.Item.PaidSuggestedPostStars || d.Item.PaidSuggestedPostTon)
                .Select(d => d.ScheduledMessageId)
                .ToList();
            await SuggestedPostRefundHelper.TryRefundOnScheduledDeleteAsync(
                mongoDatabase,
                messageAppService,
                queryProcessor,
                broadcastChannelId: peer.PeerId,
                scheduledMsgIds: paidScheduledIds,
                actorUserId: input.UserId,
                objectMessageSender: objectMessageSender);
        }

        var updates = scheduledMessageStore.BuildDeleteScheduledUpdates(peer,
            documents.Select(p => p.ScheduledMessageId).ToList());

        // The requesting session gets the update as the rpc result, the other ones by push. In a shared
        // broadcast-channel queue every admin that can see the queue is told the post is gone.
        var audience = await scheduledMessageStore.GetQueueAudienceAsync(peer, input.UserId);
        foreach (var userId in audience)
        {
            await objectMessageSender.PushMessageToPeerAsync(new Peer(PeerType.User, userId), updates,
                excludeAuthKeyId: userId == input.UserId ? input.PermAuthKeyId : null);
        }

        return requestedIds.Count == documents.Count
            ? updates
            : scheduledMessageStore.BuildDeleteScheduledUpdates(peer, requestedIds);
    }
}
