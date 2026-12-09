using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Reorder pinned forum topics.
/// <para>Possible errors</para>
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// See <a href="https://corefork.telegram.org/method/messages.reorderPinnedForumTopics" />
/// </summary>
internal sealed class ReorderPinnedForumTopicsHandler(
    IForumTopicService forumTopicService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestReorderPinnedForumTopics, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestReorderPinnedForumTopics obj)
    {
        var channelId = await forumTopicService.ResolvePeerToChannelIdAsync(input, obj.Peer);
        return await forumTopicService.ReorderPinnedForumTopicsAsync(input, channelId, obj.Order, obj.Force);
    }
}
