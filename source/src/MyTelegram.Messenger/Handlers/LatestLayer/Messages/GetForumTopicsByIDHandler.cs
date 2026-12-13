using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Get forum topics by their ID.
/// <para>Possible errors</para>
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getForumTopicsByID"/> </c></para>
/// </summary>
internal sealed class GetForumTopicsByIDHandler(
    IForumTopicService forumTopicService, MyTelegram.Messenger.Services.Bots.IBotForumService botForums)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetForumTopicsByID, MyTelegram.Schema.Messages.IForumTopics>
{
    protected override async Task<MyTelegram.Schema.Messages.IForumTopics> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetForumTopicsByID obj)
    {
        if (obj.Peer is TInputPeerUser or TInputPeerUserFromMessage) return await botForums.GetAsync(input, obj.Peer, obj.Topics, null, 0, 0, obj.Topics.Count);
        var channelId = await forumTopicService.ResolvePeerToChannelIdAsync(input, obj.Peer);
        return await forumTopicService.GetForumTopicsByIdAsync(input, channelId, obj.Topics);
    }
}
