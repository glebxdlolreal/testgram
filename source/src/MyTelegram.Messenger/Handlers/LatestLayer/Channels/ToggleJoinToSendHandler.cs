using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Set whether all users <a href="https://corefork.telegram.org/api/discussion#requiring-users-to-join-the-group">should join a discussion group in order to comment on a post »</a>.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.toggleJoinToSend"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ToggleJoinToSendHandler(
    IChannelInputResolver channelInputResolver,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    ICommandBus commandBus,
    IEventBus eventBus,
    IChatConverterService chatConverterService,
    IChannelUpdateNotifier channelUpdateNotifier)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestToggleJoinToSend, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestToggleJoinToSend obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        await channelAdminRightsChecker.CheckAdminRightAsync(channelId, input.UserId, r => r.ChangeInfo);

        var channelReadModel = await channelAppService.GetAsync((long?)channelId);
        if (channelReadModel == null || channelReadModel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        if (channelReadModel.Broadcast)
        {
            RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
        }

        if (channelReadModel.JoinToSend == obj.Enabled)
        {
            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        }

        await commandBus.PublishAsync(new ToggleJoinToSendCommand(
            ChannelId.Create(channelId),
            input.ToRequestInfo(),
            obj.Enabled));

        channelAppService.InvalidateCache(channelId);
        await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(channelId));
        await channelUpdateNotifier.NotifyChannelChangedAsync(input, channelId);

        var channel = await chatConverterService.GetChannelAsync(input, channelId, false, null, input.Layer);
        if (channel is TChannel tChannel)
        {
            tChannel.JoinToSend = obj.Enabled;
        }

        return new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateChannel { ChannelId = channelId }),
            Chats = new TVector<IChat>(channel),
            Users = new TVector<IUser>(),
            Date = CurrentDate,
            Seq = 0
        };
    }
}
