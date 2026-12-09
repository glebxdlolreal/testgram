namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Get and increase the view counter of a message sent or forwarded from a <a href="https://corefork.telegram.org/api/channel">channel</a>
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 406 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getMessagesViews"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetMessagesViewsHandler(
    IPeerHelper peerHelper,
    IChannelMessageViewsAppService channelMessageViewsAppService,
    IChannelAppService channelAppService,
    IQueryProcessor queryProcessor,
    IChannelAccessGuard? channelAccessGuard = null) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetMessagesViews, MyTelegram.Schema.Messages.IMessageViews>
{
    /// <summary>
    /// Upper bound on the ids one call may ask about. Each id costs a view lookup (and, with
    /// increment set, a command publish), so an unbounded vector turns one request into an
    /// arbitrary number of round trips.
    /// </summary>
    private const int MaxMessageIds = 100;

    protected override async Task<MyTelegram.Schema.Messages.IMessageViews> HandleCoreAsync(IRequestInput input, RequestGetMessagesViews obj)
    {
        // An empty vector used to reach obj.Id.Max() below, which throws InvalidOperationException
        // on an empty sequence and surfaced as an INTERNAL_ERROR rather than an RPC error.
        if (obj.Id == null || obj.Id.Count == 0)
        {
            RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
        }

        var messageIds = obj.Id!.Take(MaxMessageIds).ToList();

        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer.PeerType == PeerType.Channel)
        {
            IChannelReadModel? channelReadModel;
            if (channelAccessGuard != null)
            {
                var access = await channelAccessGuard.EnsureAsync(
                    input.UserId,
                    peer.PeerId,
                    ChannelAccessRequirement.View,
                    allowPeek: true);
                channelReadModel = access.Channel;
            }
            else
            {
                channelReadModel = await channelAppService.GetAsync((long?)peer.PeerId);
                channelReadModel.ThrowExceptionIfChannelDeleted();
                await channelAppService.CheckPrivateChannelAccessAsync(input.UserId, peer.PeerId, allowPeek: true);
            }

            if (channelReadModel is { Broadcast: false })
            {
                return new MyTelegram.Schema.Messages.TMessageViews
                {
                    Views = [..messageIds.Select(_ => (MyTelegram.Schema.IMessageViews)new Schema.TMessageViews()).ToList()],
                    Chats = new TVector<IChat>(),
                    Users = new TVector<IUser>()
                };
            }

            var views = await GetMessageViewsAsync(input, peer, messageIds, obj.Increment);
            return new MyTelegram.Schema.Messages.TMessageViews
            {
                Chats = new TVector<IChat>(),
                Users = new TVector<IUser>(),
                Views = [..views]
            };
        }

        var nonChannelViews = await GetMessageViewsAsync(input, peer, messageIds, obj.Increment);
        return new MyTelegram.Schema.Messages.TMessageViews
        {
            Chats = new TVector<IChat>(),
            Users = new TVector<IUser>(),
            Views = [..nonChannelViews]
        };
    }

    private async Task<IList<MyTelegram.Schema.IMessageViews>> GetMessageViewsAsync(
        IRequestInput input,
        Peer peer,
        List<int> messageIds,
        bool increment)
    {
        var validMessageIds = messageIds.Where(p => p > 0).Distinct().ToList();
        if (validMessageIds.Count == 0)
        {
            return messageIds.Select(_ => (MyTelegram.Schema.IMessageViews)new Schema.TMessageViews()).ToList();
        }

        var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;
        var messages = await queryProcessor.ProcessAsync(new GetMessagesQuery(
            ownerPeerId,
            MessageType.Unknown,
            null,
            validMessageIds,
            0,
            validMessageIds.Count,
            null,
            null,
            0,
            0,
            0,
            null,
            null,
            false,
            false,
            false,
            null,
            0
        ));

        var messageMap = messages.ToDictionary(m => m.MessageId);
        var views = new List<MyTelegram.Schema.IMessageViews>(messageIds.Count);
        var cachedViews = new Dictionary<(long ChannelId, int MessageId), MyTelegram.Schema.IMessageViews>();
        foreach (var messageId in messageIds)
        {
            if (messageId <= 0 || !messageMap.TryGetValue(messageId, out var message))
            {
                views.Add(new Schema.TMessageViews());
                continue;
            }

            if (TryGetForwardedChannelPostTarget(message, out var originalChannelId, out var originalMessageId))
            {
                var key = (originalChannelId, originalMessageId);
                if (!cachedViews.TryGetValue(key, out var forwardedView))
                {
                    var result = await channelMessageViewsAppService.GetMessageViewsAsync(
                        input.UserId,
                        input.PermAuthKeyId,
                        originalChannelId,
                        [originalMessageId],
                        increment);
                    forwardedView = result.FirstOrDefault() ?? new Schema.TMessageViews { Views = message.Views };
                    cachedViews[key] = forwardedView;
                }

                views.Add(forwardedView);
                continue;
            }

            if (peer.PeerType == PeerType.Channel)
            {
                var key = (peer.PeerId, messageId);
                if (!cachedViews.TryGetValue(key, out var channelView))
                {
                    var result = await channelMessageViewsAppService.GetMessageViewsAsync(
                        input.UserId,
                        input.PermAuthKeyId,
                        peer.PeerId,
                        [messageId],
                        increment);
                    channelView = result.FirstOrDefault() ?? new Schema.TMessageViews();
                    cachedViews[key] = channelView;
                }

                views.Add(channelView);
            }
            else
            {
                views.Add(new Schema.TMessageViews { Views = message.Views });
            }
        }

        return views;
    }

    private static bool TryGetForwardedChannelPostTarget(
        IMessageReadModel message,
        out long channelId,
        out int messageId)
    {
        if (message.FwdHeader?.FromId?.PeerType == PeerType.Channel &&
            message.FwdHeader.ChannelPost.HasValue)
        {
            channelId = message.FwdHeader.FromId.PeerId;
            messageId = message.FwdHeader.ChannelPost.Value;
            return true;
        }

        channelId = 0;
        messageId = 0;
        return false;
    }
}
