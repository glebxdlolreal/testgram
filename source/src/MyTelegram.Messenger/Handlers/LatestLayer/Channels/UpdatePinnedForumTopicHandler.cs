using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Legacy alias: pin or unpin a <a href="https://corefork.telegram.org/api/forum">forum topic</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.updatePinnedForumTopic"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class UpdatePinnedForumTopicHandler(
    IChannelInputResolver channelInputResolver,
    IForumTopicService forumTopicService)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestUpdatePinnedForumTopic, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestUpdatePinnedForumTopic obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        return await forumTopicService.UpdatePinnedForumTopicAsync(input, channelId, obj.TopicId, obj.Pinned);
    }
}
