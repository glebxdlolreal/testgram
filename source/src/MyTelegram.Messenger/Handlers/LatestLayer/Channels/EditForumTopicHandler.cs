using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Legacy alias: edit a <a href="https://corefork.telegram.org/api/forum">forum topic</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.editForumTopic"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class EditForumTopicHandler(
    IChannelInputResolver channelInputResolver,
    IForumTopicService forumTopicService)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestEditForumTopic, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestEditForumTopic obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        return await forumTopicService.EditForumTopicAsync(
            input,
            channelId,
            obj.TopicId,
            obj.Title,
            obj.IconEmojiId,
            obj.Closed,
            obj.Hidden);
    }
}
