using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Create a <a href="https://corefork.telegram.org/api/forum">forum topic</a>; requires <a href="https://corefork.telegram.org/api/rights"><code>manage_topics</code> rights</a>.
/// <para>Possible errors</para>
/// Code Type Description
/// 400 CHANNEL_FORUM_MISSING This supergroup is not a forum.
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// See <a href="https://corefork.telegram.org/method/messages.createForumTopic" />
/// </summary>
internal sealed class CreateForumTopicHandler(
    IForumTopicService forumTopicService, MyTelegram.Messenger.Services.Bots.IBotForumService botForums)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestCreateForumTopic, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestCreateForumTopic obj)
    {
        if (obj.Peer is TInputPeerUser or TInputPeerUserFromMessage) return await botForums.CreateAsync(input, obj);
        var channelId = await forumTopicService.ResolvePeerToChannelIdAsync(input, obj.Peer);
        return await forumTopicService.CreateForumTopicAsync(
            input,
            channelId,
            obj.Title,
            obj.IconColor,
            obj.IconEmojiId,
            obj.RandomId,
            obj.SendAs,
            obj.TitleMissing);
    }
}
