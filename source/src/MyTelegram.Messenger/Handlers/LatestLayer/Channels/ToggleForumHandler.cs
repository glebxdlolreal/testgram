using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Enable or disable <a href="https://corefork.telegram.org/api/forum">forum functionality</a> in a supergroup.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_DISCUSSION_UNALLOWED You can't enable forum topics in a discussion group linked to a channel.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.toggleForum"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ToggleForumHandler(
    IChannelInputResolver channelInputResolver,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    ICommandBus commandBus,
    IEventBus eventBus,
    IMongoDatabase mongoDatabase,
    IChatConverterService chatConverterService,
    IChannelUpdateNotifier channelUpdateNotifier,
    IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestToggleForum, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestToggleForum obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        await channelAdminRightsChecker.ThrowIfNotChannelOwnerAsync(channelId, input.UserId);

        var channelReadModel = await channelAppService.GetAsync((long?)channelId);
        if (channelReadModel == null || channelReadModel.IsDeleted || channelReadModel.IsMonoforum)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        if (channelReadModel.Broadcast)
        {
            RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
        }

        if (channelReadModel.LinkedChatId.HasValue)
        {
            RpcErrors.RpcErrors400.ChatDiscussionUnallowed.ThrowRpcError();
        }

        var newTabs = obj.Enabled && obj.Tabs;
        if (channelReadModel.Forum == obj.Enabled && channelReadModel.ForumTabs == newTabs)
        {
            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        }

        if (obj.Enabled && !channelReadModel.Forum)
        {
            var minParticipants = appConfigHelper?.GetInt32Value("forum_upgrade_participants_min", 0) ?? 0;
            if (minParticipants > 0 && (channelReadModel.ParticipantsCount ?? 0) < minParticipants)
            {
                RpcErrors.RpcErrors400.ParticipantsTooFew.ThrowRpcError();
            }
        }

        await commandBus.PublishAsync(new ToggleForumCommand(
            ChannelId.Create(channelId),
            input.ToRequestInfo(),
            obj.Enabled,
            newTabs));

        channelAppService.InvalidateCache(channelId);
        await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(channelId));

        // Create General topic when enabling forum.
        if (obj.Enabled)
        {
            await ForumTopicHelper.EnsureGeneralTopicAsync(mongoDatabase, channelId, input.UserId);
        }

        await AdminLogHelper.LogToggleForum(mongoDatabase, channelId, input.UserId, obj.Enabled);
        await channelUpdateNotifier.NotifyChannelChangedAsync(input, channelId);

        var channel = await chatConverterService.GetChannelAsync(input, channelId, false, null);
        if (channel is TChannel tChannel)
        {
            tChannel.Forum = obj.Enabled;
            tChannel.ForumTabs = newTabs;
        }

        return new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateChannel { ChannelId = channelId }),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat> { channel },
            Date = CurrentDate
        };
    }
}
