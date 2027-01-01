namespace MyTelegram.Messenger.Handlers.LatestLayer.Feed;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/feed.setChannelHidden" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ?] [Bot ?] [Anonymous ?]
/// </remarks>
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Feed;

internal sealed class SetChannelHiddenHandler(IChannelInputResolver resolver, IQueryProcessor queries, IFeedHiddenChannelsStore store) : RpcResultObjectHandler<MyTelegram.Schema.Feed.RequestSetChannelHidden, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Feed.RequestSetChannelHidden obj)
    {
        var channelId = await resolver.ResolveChannelIdAsync(input, obj.Channel);
        var channel = await queries.ProcessAsync(new GetChannelByIdQuery(channelId));
        if (channel is null || channel.IsDeleted || !channel.Broadcast) RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        if (await queries.ProcessAsync(new GetChannelMemberByUserIdQuery(channelId, input.UserId)) is not { Left: false, Kicked: false }) RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        await store.SetAsync(input.UserId, channelId, obj.Hidden);
        return new TBoolTrue();
    }
}
