using MyTelegram.Messenger.Services.Scheduled;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Send scheduled messages right away
/// Possible errors
/// Code Type Description
/// 400 MESSAGE_ID_INVALID The provided message id is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 500 RANDOM_ID_DUPLICATE You provided a random ID that was already used.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.sendScheduledMessages"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SendScheduledMessagesHandler(
    IPeerHelper peerHelper,
    IScheduledMessageStore scheduledMessageStore,
    IScheduledMessageDispatcher scheduledMessageDispatcher,
    IBlockCacheAppService blockCacheAppService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSendScheduledMessages, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(IRequestInput input,
        MyTelegram.Schema.Messages.RequestSendScheduledMessages obj)
    {
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (peer!.PeerType == PeerType.User && peer.PeerId != input.UserId)
        {
            if (await blockCacheAppService.IsBlockedAsync(peer.PeerId, input.UserId))
            {
                RpcErrors.RpcErrors403.UserIsBlocked.ThrowRpcError();
            }

            if (await blockCacheAppService.IsBlockedAsync(input.UserId, peer.PeerId))
            {
                RpcErrors.RpcErrors400.YouBlockedUser.ThrowRpcError();
            }
        }

        var sharedQueue = await scheduledMessageStore.CheckQueueAccessAsync(peer, input.UserId);
        var documents = await scheduledMessageStore.GetQueueAsync(peer, input.UserId, sharedQueue, obj.Id.ToList());
        if (documents.Count == 0 || documents.Count != obj.Id.Distinct().Count())
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        if (documents.Any(d => d.Item.PaidSuggestedPostStars || d.Item.PaidSuggestedPostTon))
        {
            // Paid suggested posts have a mutually agreed publishing time and cannot be forced early.
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        // The messages themselves are delivered by the send pipeline (updateNewMessage with the
        // from_scheduled flag); this answer only reports that the queue was flushed.
        await using var claim = await scheduledMessageStore.ClaimForUpdateAsync(documents);
        return await scheduledMessageDispatcher.FlushAsync(claim.Documents, input.ToRequestInfo());
    }
}
