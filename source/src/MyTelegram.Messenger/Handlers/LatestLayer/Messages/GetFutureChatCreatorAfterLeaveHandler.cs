using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Returns the user who will become the creator of the chat/group/channel if the current creator leaves.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getFutureChatCreatorAfterLeave"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetFutureChatCreatorAfterLeaveHandler(
    IChatOwnershipTransferService ownershipTransferService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetFutureChatCreatorAfterLeave, MyTelegram.Schema.IUser>
{
    protected override async Task<MyTelegram.Schema.IUser> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetFutureChatCreatorAfterLeave obj)
    {
        var channelId = await ownershipTransferService.ResolvePeerToChannelIdAsync(input, obj.Peer);
        return await ownershipTransferService.GetFutureCreatorAfterLeaveAsync(input, channelId);
    }
}
