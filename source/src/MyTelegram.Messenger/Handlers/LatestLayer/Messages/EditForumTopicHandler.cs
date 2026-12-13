using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Edit <a href="https://corefork.telegram.org/api/forum">forum topic</a>; requires <a href="https://corefork.telegram.org/api/rights"><code>manage_topics</code> rights</a>.
/// <para>Possible errors</para>
/// Code Type Description
/// 400 TOPIC_ID_INVALID The specified topic ID is invalid.
/// 400 TOPIC_NOT_MODIFIED The updated topic info is equal to the current topic info, nothing was changed.
/// See <a href="https://corefork.telegram.org/method/messages.editForumTopic" />
/// </summary>
internal sealed class EditForumTopicHandler(
    IForumTopicService forumTopicService, MyTelegram.Messenger.Services.Bots.IBotForumService botForums)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestEditForumTopic, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestEditForumTopic obj)
    {
        if (obj.Peer is TInputPeerUser or TInputPeerUserFromMessage) return await botForums.EditAsync(input, obj);
        var channelId = await forumTopicService.ResolvePeerToChannelIdAsync(input, obj.Peer);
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
