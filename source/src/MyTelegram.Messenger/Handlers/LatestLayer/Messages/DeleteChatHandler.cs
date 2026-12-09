using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Impl;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Delete a <a href="https://corefork.telegram.org/api/channel">chat</a>.
/// Possible errors
/// Code Type Description
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.deleteChat"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// Basic groups are backed by supergroups (ChannelAggregate) in this server, so deleting a chat
/// verifies creator ownership and executes DeleteChannelCommand with ReqMsgId = 0 so the handler
/// returns <see cref="TBoolTrue"/> while EventFlow still pushes channel deletion updates.
/// </remarks>
internal sealed class DeleteChatHandler(
    ICommandBus commandBus,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IChannelAppService channelAppService,
    IChannelDeletionCleanupService channelDeletionCleanupService,
    IEventBus eventBus,
    ILogger<DeleteChatHandler> logger)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestDeleteChat, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestDeleteChat obj)
    {
        if (obj.ChatId <= 0)
        {
            RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
        }

        var channel = await channelAppService.GetAsync((long?)obj.ChatId);
        if (channel == null || channel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
        }

        await channelAdminRightsChecker.ThrowIfNotChannelOwnerAsync(obj.ChatId, input.UserId);

        // Detach ReqMsgId so ChannelDomainEventHandler does not send an IUpdates RPC response
        // for this IBool method, while still broadcasting deletion updates to other sessions/members.
        var detachedRequestInfo = input.ToRequestInfo() with
        {
            ReqMsgId = 0,
            RequestId = Guid.NewGuid()
        };
        await commandBus.PublishAsync(new DeleteChannelCommand(ChannelId.Create(obj.ChatId), detachedRequestInfo));

        channelAppService.InvalidateCache(obj.ChatId);
        await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(obj.ChatId));

        var userNames = new List<string>();
        if (!string.IsNullOrEmpty(channel!.UserName))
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
                logger.LogWarning(ex, "Failed to release username {UserName} for deleted chat {ChatId}", userName, obj.ChatId);
            }
        }

        try
        {
            await channelDeletionCleanupService.CleanupDeletedChannelAsync(obj.ChatId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to clean up dialogs and memberships for deleted chat {ChatId}", obj.ChatId);
        }

        return new TBoolTrue();
    }
}
