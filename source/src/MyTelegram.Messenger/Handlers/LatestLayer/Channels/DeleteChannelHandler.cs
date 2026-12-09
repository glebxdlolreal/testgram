using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Impl;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;
/// <summary>
/// Delete a <a href="https://corefork.telegram.org/api/channel">channel/supergroup</a>
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 406 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 406 CHANNEL_TOO_LARGE Channel is too large to be deleted; this error is issued when trying to delete channels with more than 1000 members (subject to change).
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 403 CHAT_WRITE_FORBIDDEN You can't write in this chat.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.deleteChannel"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class DeleteChannelHandler(
    ICommandBus commandBus,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IPeerHelper peerHelper,
    IChannelAppService channelAppService,
    IChannelDeletionCleanupService channelDeletionCleanupService,
    ILogger<DeleteChannelHandler> logger,
    IChannelInputResolver? channelInputResolver = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestDeleteChannel, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Channels.RequestDeleteChannel obj)
    {
        var channelId = channelInputResolver != null
            ? await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel)
            : peerHelper.GetChannel(obj.Channel).PeerId;
        await channelAdminRightsChecker.ThrowIfNotChannelOwnerAsync(channelId, input.UserId);
        var peer = new Peer(PeerType.Channel, channelId);
        var channel = await channelAppService.GetAsync((long?)peer.PeerId);
        if (channel == null || channel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        }

        var command = new DeleteChannelCommand(ChannelId.Create(peer.PeerId), input.ToRequestInfo());
        await commandBus.PublishAsync(command);
        channelAppService.InvalidateCache(peer.PeerId);

        if (channel != null)
        {
            var userNames = new List<string>();
            if (!string.IsNullOrEmpty(channel.UserName))
            {
                userNames.Add(channel.UserName);
            }

            if (channel.Usernames?.Count > 0)
            {
                userNames.AddRange(channel.Usernames.Select(p => p.Username));
            }

            foreach (var userName in userNames
                         .Where(p => !string.IsNullOrEmpty(p))
                         .Select(p => p.ToLowerInvariant())
                         .Distinct())
            {
                try
                {
                    await commandBus.PublishAsync(new DeleteUserNameCommand(UserNameId.Create(userName)));
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to release username {UserName} for deleted channel {ChannelId}", userName, peer.PeerId);
                }
            }
        }

        try
        {
            await channelDeletionCleanupService.CleanupDeletedChannelAsync(peer.PeerId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to clean up dialogs and memberships for deleted channel {ChannelId}", peer.PeerId);
        }

        return null!;
    }
}
