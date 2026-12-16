using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;
/// <summary>
/// Set whether all users should <a href="https://corefork.telegram.org/api/invites#join-requests">request admin approval to join the group »</a>.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 400 CHAT_PUBLIC_REQUIRED You can only enable join requests in public groups.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.toggleJoinRequest"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ToggleJoinRequestHandler(
    IChannelInputResolver channelInputResolver,
    ICommandBus commandBus, IChannelAppService channels, IAccessHashHelper2 hashes,
    IFromMessagePeerResolver contexts, IUserConverterService users,
    IChannelAdminRightsChecker channelAdminRightsChecker) : RpcResultObjectHandler<RequestToggleJoinRequest, IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestToggleJoinRequest obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        await channelAdminRightsChecker.CheckAdminRightAsync(channelId, input.UserId, p => p.ChangeInfo);
        var group = await channels.GetAsync(channelId);
        long? guard = obj.Enabled ? group.GuardBotId : null;
        if (obj.GuardBot is TInputUserEmpty) guard = null;
        else if (obj.GuardBot != null)
        {
            if (!obj.Enabled) RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
            if (obj.GuardBot is TInputUser bot)
            {
                await hashes.CheckAccessHashAsync(input, bot);
                guard = bot.UserId;
            }
            else if (obj.GuardBot is TInputUserFromMessage context)
                guard = await contexts.ResolveUserIdAsync(input, context.Peer, context.MsgId, context.UserId);
            else RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
            if (!guard.HasValue || !BotGuardService.IsGuard(group, guard.Value) ||
                await users.GetUserAsync(input, guard.Value) is not { Bot: true, BotGuard: true, Deleted: false })
                RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        }
        var command = new ToggleJoinRequestCommand(ChannelId.Create(channelId), input.ToRequestInfo(), obj.Enabled,
            guard, obj.Enabled && (obj.ApplyToInvites || group.ApplyToInvites));
        await commandBus.PublishAsync(command);
        return null!;
    }
}