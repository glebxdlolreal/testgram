using MyTelegram.Messenger.Services.Channels;
using RequestDeleteHistory = MyTelegram.Schema.Channels.RequestDeleteHistory;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;
/// <summary>
/// Delete the history of a <a href="https://corefork.telegram.org/api/channel">supergroup</a>
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PARICIPANT_MISSING The current user is not in the channel.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 CHANNEL_TOO_BIG This channel has too many participants (&gt;1000) to be deleted.
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.deleteHistory"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class DeleteHistoryHandler(
    IQueryProcessor queryProcessor,
    ICommandBus commandBus,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IChannelInputResolver channelInputResolver) : RpcResultObjectHandler<RequestDeleteHistory, IUpdates> //, IShouldCacheRequest
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestDeleteHistory obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        if (obj.ForEveryone)
        {
            await channelAdminRightsChecker.CheckAdminRightAsync(channelId, input.UserId, adminRights => adminRights.DeleteMessages, RpcErrors.RpcErrors403.ChatAdminRequired);
            await DeleteChannelHistoryForEveryoneAsync(channelId, input);
        }
        else
        {
            var command = new ClearChannelHistoryCommand(DialogId.Create(input.UserId, PeerType.Channel, channelId), input.ToRequestInfo(), obj.MaxId);
            await commandBus.PublishAsync(command);
        }

        return null !;
    }

    private async Task DeleteChannelHistoryForEveryoneAsync(long channelId, IRequestInput input)
    {
        var messageIds = (await queryProcessor.ProcessAsync(new GetMessageIdListByChannelIdQuery(channelId, MyTelegramConsts.ClearHistoryDefaultPageSize), default)).ToList();
        // keep first message(create channel message)
        messageIds.Remove(1);
        if (messageIds.Count > 0)
        {
            var newTopMessageId = await queryProcessor.ProcessAsync(new GetTopMessageIdQuery(channelId, messageIds));
            var command = new StartDeleteParticipantHistoryCommand(TempId.New, input.ToRequestInfo(), channelId, messageIds, newTopMessageId);
            await commandBus.PublishAsync(command);
        }
    }
}