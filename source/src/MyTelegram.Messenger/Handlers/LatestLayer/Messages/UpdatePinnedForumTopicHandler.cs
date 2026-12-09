using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Pin or unpin <a href="https://corefork.telegram.org/api/forum">forum topics</a>.
/// See <a href="https://corefork.telegram.org/method/messages.updatePinnedForumTopic" />
/// </summary>
internal sealed class UpdatePinnedForumTopicHandler(
    IForumTopicService forumTopicService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestUpdatePinnedForumTopic, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestUpdatePinnedForumTopic obj)
    {
        var channelId = await forumTopicService.ResolvePeerToChannelIdAsync(input, obj.Peer);
        return await forumTopicService.UpdatePinnedForumTopicAsync(input, channelId, obj.TopicId, obj.Pinned);
    }
}
