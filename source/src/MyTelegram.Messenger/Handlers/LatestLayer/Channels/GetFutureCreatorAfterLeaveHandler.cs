using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Returns the user who will become the creator of the channel/supergroup if the current creator leaves.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.getFutureCreatorAfterLeave"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetFutureCreatorAfterLeaveHandler(
    IChannelInputResolver channelInputResolver,
    IChatOwnershipTransferService ownershipTransferService)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestGetFutureCreatorAfterLeave, MyTelegram.Schema.IUser>
{
    protected override async Task<MyTelegram.Schema.IUser> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestGetFutureCreatorAfterLeave obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        return await ownershipTransferService.GetFutureCreatorAfterLeaveAsync(input, channelId);
    }
}
