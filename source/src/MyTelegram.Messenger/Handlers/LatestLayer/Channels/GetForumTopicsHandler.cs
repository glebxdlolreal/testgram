using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Legacy alias: get topics of a <a href="https://corefork.telegram.org/api/forum">forum</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.getForumTopics"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetForumTopicsHandler(
    IChannelInputResolver channelInputResolver,
    IForumTopicService forumTopicService)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestGetForumTopics, MyTelegram.Schema.Messages.IForumTopics>
{
    protected override async Task<MyTelegram.Schema.Messages.IForumTopics> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestGetForumTopics obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        return await forumTopicService.GetForumTopicsAsync(
            input,
            channelId,
            obj.Q,
            obj.OffsetDate,
            obj.OffsetId,
            obj.OffsetTopic,
            obj.Limit);
    }
}
