namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Authorization and audience resolution for <a href="https://corefork.telegram.org/api/monoforum">monoforum topics</a>.
/// <para>
/// A monoforum channel holds one private topic per user (keyed by <c>saved_peer_id</c>). Only the topic
/// owner and admins of the linked broadcast channel who hold <c>ManageDirectMessages</c> (plus the creator)
/// may read, write, or receive updates for that topic.
/// </para>
/// </summary>
public static class MonoforumAccessHelper
{
    /// <summary>
    /// Throws <c>CHAT_ADMIN_REQUIRED</c> unless the caller owns <paramref name="topicPeer"/> or holds the
    /// <c>ManageDirectMessages</c> right on the broadcast side of <paramref name="monoforum"/>.
    /// </summary>
    public static async Task EnsureCanReadTopicAsync(
        IChannelReadModel monoforum,
        Peer topicPeer,
        long userId,
        IChannelAppService channelAppService)
    {
        if (topicPeer.PeerType is not (PeerType.User or PeerType.Self))
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (topicPeer.PeerId == userId)
        {
            return;
        }

        if (!await CanManageDirectMessagesAsync(monoforum, userId, channelAppService))
        {
            RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();
        }
    }

    /// <summary>
    /// Throws <c>CHAT_ADMIN_REQUIRED</c> unless the caller owns <paramref name="topicPeer"/> or holds
    /// <c>ManageDirectMessages</c> on the linked broadcast channel (used before any write/upload/charge
    /// side effects in send/forward handlers).
    /// </summary>
    public static async Task EnsureCanWriteTopicAsync(
        IChannelReadModel monoforum,
        Peer topicPeer,
        long userId,
        IChannelAppService channelAppService)
    {
        if (topicPeer.PeerType is not (PeerType.User or PeerType.Self))
        {
            RpcErrors.RpcErrors400.ReplyToMonoforumPeerInvalid.ThrowRpcError();
        }

        if (topicPeer.PeerId == userId)
        {
            return;
        }

        if (!await CanManageDirectMessagesAsync(monoforum, userId, channelAppService))
        {
            RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();
        }
    }

    public static async Task EnsureCanWriteTopicAsync(
        IChannelReadModel monoforum,
        Peer topicPeer,
        long userId,
        IQueryProcessor queryProcessor)
    {
        if (topicPeer.PeerType is not (PeerType.User or PeerType.Self))
        {
            RpcErrors.RpcErrors400.ReplyToMonoforumPeerInvalid.ThrowRpcError();
        }

        if (topicPeer.PeerId == userId)
        {
            return;
        }

        if (monoforum.CreatorId == userId)
        {
            return;
        }

        var linkedChannel = monoforum.LinkedMonoforumId.HasValue
            ? await queryProcessor.ProcessAsync(new GetChannelByIdQuery(monoforum.LinkedMonoforumId.Value))
            : null;
        if (!CanManageDirectMessages(linkedChannel, userId))
        {
            RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();
        }
    }

    public static async Task<IChannelReadModel?> GetLinkedBroadcastChannelAsync(
        IChannelReadModel monoforum,
        IQueryProcessor queryProcessor)
    {
        if (!monoforum.LinkedMonoforumId.HasValue)
        {
            return null;
        }

        return await queryProcessor.ProcessAsync(new GetChannelByIdQuery(monoforum.LinkedMonoforumId.Value));
    }

    /// <summary>
    /// Throws <c>CHAT_ADMIN_REQUIRED</c> unless the caller may see every topic of the monoforum.
    /// </summary>
    public static async Task EnsureCanReadAllTopicsAsync(
        IChannelReadModel monoforum,
        long userId,
        IChannelAppService channelAppService)
    {
        if (!await CanManageDirectMessagesAsync(monoforum, userId, channelAppService))
        {
            RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();
        }
    }

    /// <summary>
    /// Non-throwing form of <see cref="EnsureCanReadAllTopicsAsync"/>, for the listing/history methods that
    /// narrow their scope to the caller's own topic instead of failing outright.
    /// </summary>
    public static Task<bool> CanManageAllTopicsAsync(
        IChannelReadModel monoforum,
        long userId,
        IChannelAppService channelAppService)
    {
        return CanManageDirectMessagesAsync(monoforum, userId, channelAppService);
    }

    /// <summary>True when <paramref name="topicPeer"/> is the caller's own topic.</summary>
    public static bool IsOwnTopic(Peer? topicPeer, long userId)
    {
        return topicPeer is not null
               && topicPeer.PeerType is PeerType.User or PeerType.Self
               && topicPeer.PeerId == userId;
    }

    public static async Task<IChannelReadModel?> GetLinkedBroadcastChannelAsync(
        IChannelReadModel monoforum,
        IChannelAppService channelAppService)
    {
        if (!monoforum.LinkedMonoforumId.HasValue)
        {
            return null;
        }

        return await channelAppService.GetAsync((long?)monoforum.LinkedMonoforumId.Value);
    }

    /// <summary>
    /// True when <paramref name="userId"/> is the creator of <paramref name="broadcastChannel"/> or holds
    /// <c>ManageDirectMessages</c> on it.
    /// </summary>
    public static bool CanManageDirectMessages(IChannelReadModel? broadcastChannel, long userId)
    {
        if (broadcastChannel == null)
        {
            return false;
        }

        if (broadcastChannel.CreatorId == userId)
        {
            return true;
        }

        var admin = broadcastChannel.AdminList.FirstOrDefault(p => p.UserId == userId);
        return admin?.AdminRights.ManageDirectMessages == true;
    }

    /// <summary>
    /// True when <paramref name="userId"/> may approve a user-suggested post on <paramref name="broadcastChannel"/>:
    /// creator, or an admin holding both <c>ManageDirectMessages</c> and <c>PostMessages</c>
    /// (matching TDLib <c>MessagesManager::can_approve_message</c>).
    /// </summary>
    public static bool CanApproveSuggestedPost(IChannelReadModel? broadcastChannel, long userId)
    {
        if (broadcastChannel == null)
        {
            return false;
        }

        if (broadcastChannel.CreatorId == userId)
        {
            return true;
        }

        var admin = broadcastChannel.AdminList.FirstOrDefault(p => p.UserId == userId);
        return admin is { AdminRights: { ManageDirectMessages: true, PostMessages: true } };
    }

    /// <summary>
    /// True when <paramref name="userId"/> may post to <paramref name="broadcastChannel"/>.
    /// </summary>
    public static bool CanPostToBroadcastChannel(IChannelReadModel? broadcastChannel, long userId)
    {
        if (broadcastChannel == null)
        {
            return false;
        }

        if (broadcastChannel.CreatorId == userId)
        {
            return true;
        }

        var admin = broadcastChannel.AdminList.FirstOrDefault(p => p.UserId == userId);
        return admin?.AdminRights.PostMessages == true;
    }

    /// <summary>
    /// Returns every user id that may receive live updates for a monoforum topic:
    /// the topic owner (<paramref name="topicUserId"/>), the broadcast channel creator, and every admin
    /// holding <c>ManageDirectMessages</c>.
    /// </summary>
    public static async Task<HashSet<long>> GetTopicAudienceUserIdsAsync(
        IChannelReadModel monoforum,
        long? topicUserId,
        IChannelAppService channelAppService)
    {
        var audience = new HashSet<long>();
        if (topicUserId is > 0)
        {
            audience.Add(topicUserId.Value);
        }

        if (monoforum.CreatorId > 0)
        {
            audience.Add(monoforum.CreatorId);
        }

        var linkedChannel = await GetLinkedBroadcastChannelAsync(monoforum, channelAppService);
        if (linkedChannel != null)
        {
            if (linkedChannel.CreatorId > 0)
            {
                audience.Add(linkedChannel.CreatorId);
            }

            foreach (var admin in linkedChannel.AdminList)
            {
                if (admin.AdminRights.ManageDirectMessages)
                {
                    audience.Add(admin.UserId);
                }
            }
        }

        return audience;
    }

    private static async Task<bool> CanManageDirectMessagesAsync(
        IChannelReadModel monoforum,
        long userId,
        IChannelAppService channelAppService)
    {
        if (monoforum.CreatorId == userId)
        {
            return true;
        }

        var linkedChannel = await GetLinkedBroadcastChannelAsync(monoforum, channelAppService);
        return CanManageDirectMessages(linkedChannel, userId);
    }
}
