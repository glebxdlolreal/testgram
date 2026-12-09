using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Legacy alias: reorder pinned <a href="https://corefork.telegram.org/api/forum">forum topics</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.reorderPinnedForumTopics"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class ReorderPinnedForumTopicsHandler(
    IChannelInputResolver channelInputResolver,
    IForumTopicService forumTopicService)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestReorderPinnedForumTopics, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestReorderPinnedForumTopics obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        return await forumTopicService.ReorderPinnedForumTopicsAsync(input, channelId, obj.Order, obj.Force);
    }
}
