using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Transfer channel ownership.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.editCreator"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class EditCreatorHandler(
    IChannelInputResolver channelInputResolver,
    IChatOwnershipTransferService ownershipTransferService)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestEditCreator, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestEditCreator obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        return await ownershipTransferService.TransferOwnershipAsync(input, channelId, obj.UserId, obj.Password);
    }
}
