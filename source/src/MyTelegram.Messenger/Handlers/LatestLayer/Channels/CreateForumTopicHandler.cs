using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Legacy alias: create a <a href="https://corefork.telegram.org/api/forum">forum topic</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.createForumTopic"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class CreateForumTopicHandler(
    IChannelInputResolver channelInputResolver,
    IForumTopicService forumTopicService)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestCreateForumTopic, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestCreateForumTopic obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        return await forumTopicService.CreateForumTopicAsync(
            input,
            channelId,
            obj.Title,
            obj.IconColor,
            obj.IconEmojiId,
            obj.RandomId,
            obj.SendAs,
            titleMissing: false);
    }
}
