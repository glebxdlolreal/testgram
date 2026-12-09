using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Convert a <a href="https://corefork.telegram.org/api/channel">supergroup</a> to a <a href="https://corefork.telegram.org/api/channel">gigagroup</a>.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_ID_INVALID The specified supergroup ID is invalid.
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 403 CHAT_WRITE_FORBIDDEN You can't write in this chat.
/// 400 FORUM_ENABLED You can't execute the specified action because the group is a <a href="https://corefork.telegram.org/api/forum">forum</a>, disable forum functionality to continue.
/// 400 PARTICIPANTS_TOO_FEW Not enough participants.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.convertToGigagroup"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ConvertToGigagroupHandler(
    IChannelInputResolver channelInputResolver,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    ICommandBus commandBus,
    IEventBus eventBus,
    IChatConverterService chatConverterService,
    IChannelUpdateNotifier channelUpdateNotifier)
    : RpcResultObjectHandler<RequestConvertToGigagroup, IUpdates>
{
    private const int MinParticipantsForGigagroup = 200;

    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestConvertToGigagroup obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        await channelAdminRightsChecker.ThrowIfNotChannelOwnerAsync(channelId, input.UserId);

        var channelReadModel = await channelAppService.GetAsync((long?)channelId);
        if (channelReadModel == null || channelReadModel.IsDeleted || channelReadModel.Broadcast || channelReadModel.IsMonoforum)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        if (channelReadModel.Forum)
        {
            RpcErrors.RpcErrors400.ForumEnabled.ThrowRpcError();
        }

        if (channelReadModel.Gigagroup)
        {
            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        }

        if ((channelReadModel.ParticipantsCount ?? 0) < MinParticipantsForGigagroup)
        {
            RpcErrors.RpcErrors400.ParticipantsTooFew.ThrowRpcError();
        }

        await commandBus.PublishAsync(new ConvertToGigagroupCommand(ChannelId.Create(channelId), input.ToRequestInfo()));
        channelAppService.InvalidateCache(channelId);
        await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(channelId));

        await channelUpdateNotifier.NotifyChannelChangedAsync(input, channelId);

        var channel = await chatConverterService.GetChannelAsync(input, channelId, false, false, input.Layer);
        if (channel is TChannel tChannel)
        {
            tChannel.Gigagroup = true;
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
