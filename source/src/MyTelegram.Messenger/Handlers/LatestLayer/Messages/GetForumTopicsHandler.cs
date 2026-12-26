using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Get forum topics of a forum.
/// <para>Possible errors</para>
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getForumTopics"/> </c></para>
/// </summary>
internal sealed class GetForumTopicsHandler(
    IForumTopicService forumTopicService, MyTelegram.Messenger.Services.Bots.IBotForumService botForums)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetForumTopics, MyTelegram.Schema.Messages.IForumTopics>
{
    protected override async Task<MyTelegram.Schema.Messages.IForumTopics> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetForumTopics obj)
    {
        if (obj.Peer is TInputPeerUser or TInputPeerUserFromMessage) return await botForums.GetAsync(input, obj.Peer, null, obj.Q, obj.OffsetDate, obj.OffsetTopic, obj.Limit, obj.IconEmojiId, obj.Closed);
        var channelId = await forumTopicService.ResolvePeerToChannelIdAsync(input, obj.Peer);
        return await forumTopicService.GetForumTopicsAsync(
            input,
            channelId,
            obj.Q,
            obj.OffsetDate,
            obj.OffsetId,
            obj.OffsetTopic,
            obj.Limit,
            obj.IconEmojiId,
            obj.Closed);
    }
}
