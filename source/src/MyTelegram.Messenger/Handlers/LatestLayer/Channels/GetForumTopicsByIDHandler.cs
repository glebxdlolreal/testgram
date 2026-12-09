using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Legacy alias: get <a href="https://corefork.telegram.org/api/forum">forum topics</a> by their IDs.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.getForumTopicsByID"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetForumTopicsByIDHandler(
    IChannelInputResolver channelInputResolver,
    IForumTopicService forumTopicService)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestGetForumTopicsByID, MyTelegram.Schema.Messages.IForumTopics>
{
    protected override async Task<MyTelegram.Schema.Messages.IForumTopics> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestGetForumTopicsByID obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        return await forumTopicService.GetForumTopicsByIdAsync(input, channelId, obj.Topics);
    }
}
