using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Legacy alias: delete all messages in a <a href="https://corefork.telegram.org/api/forum">forum topic</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.deleteTopicHistory"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class DeleteTopicHistoryHandler(
    IChannelInputResolver channelInputResolver,
    IForumTopicService forumTopicService)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestDeleteTopicHistory, MyTelegram.Schema.Messages.IAffectedHistory>
{
    protected override async Task<MyTelegram.Schema.Messages.IAffectedHistory> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestDeleteTopicHistory obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        return await forumTopicService.DeleteTopicHistoryAsync(input, channelId, obj.TopMsgId);
    }
}
