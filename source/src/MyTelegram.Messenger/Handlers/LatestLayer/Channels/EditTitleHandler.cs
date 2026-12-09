using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;
/// <summary>
/// Edit the name of a <a href="https://corefork.telegram.org/api/channel">channel/supergroup</a>
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 403 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_INVALID Invalid chat.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 400 CHAT_TITLE_EMPTY No chat title provided.
/// 403 CHAT_WRITE_FORBIDDEN You can't write in this chat.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.editTitle"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class EditTitleHandler(
    ICommandBus commandBus,
    IRandomHelper randomHelper,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor,
    IChannelInputResolver channelInputResolver) : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestEditTitle, MyTelegram.Schema.IUpdates>
{
    private const int MaxTitleLength = 128;

    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestEditTitle obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);

        if (string.IsNullOrWhiteSpace(obj.Title))
        {
            RpcErrors.RpcErrors400.ChatTitleEmpty.ThrowRpcError();
        }

        if (obj.Title.Length > MaxTitleLength)
        {
            RpcErrors.RpcErrors400.TitleInvalid.ThrowRpcError();
        }

        await channelAdminRightsChecker.CheckAdminRightAsync(channelId, input.UserId, adminRights => adminRights.ChangeInfo);

        // Get current title for admin log
        var channelReadModel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(channelId));
        var prevTitle = channelReadModel?.Title ?? "";

        // Log to admin log
        await AdminLogHelper.LogChangeTitle(mongoDatabase, channelId, input.UserId, prevTitle, obj.Title);

        var command = new EditChannelTitleCommand(ChannelId.Create(channelId), input.ToRequestInfo(), obj.Title, new TMessageActionChatEditTitle { Title = obj.Title }, randomHelper.NextInt64());
        await commandBus.PublishAsync(command, CancellationToken.None);

        return null !;
    }
}