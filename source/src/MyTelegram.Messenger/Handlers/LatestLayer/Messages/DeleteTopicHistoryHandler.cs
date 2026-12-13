using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Delete all messages in a <a href="https://corefork.telegram.org/api/forum">forum topic</a>.
/// <para>Possible errors</para>
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 TOPIC_ID_INVALID The specified topic ID is invalid.
/// See <a href="https://corefork.telegram.org/method/messages.deleteTopicHistory" />
/// </summary>
internal sealed class DeleteTopicHistoryHandler(
    IForumTopicService forumTopicService, MyTelegram.Messenger.Services.Bots.IBotForumService botForums)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestDeleteTopicHistory, MyTelegram.Schema.Messages.IAffectedHistory>
{
    protected override async Task<MyTelegram.Schema.Messages.IAffectedHistory> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestDeleteTopicHistory obj)
    {
        if (obj.Peer is TInputPeerUser or TInputPeerUserFromMessage) return await botForums.DeleteAsync(input, obj);
        var channelId = await forumTopicService.ResolvePeerToChannelIdAsync(input, obj.Peer);
        return await forumTopicService.DeleteTopicHistoryAsync(input, channelId, obj.TopMsgId);
    }
}
