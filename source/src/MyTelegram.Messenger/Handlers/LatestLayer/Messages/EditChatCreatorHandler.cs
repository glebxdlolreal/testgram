using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Transfer chat/group/channel ownership.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.editChatCreator"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class EditChatCreatorHandler(
    IChatOwnershipTransferService ownershipTransferService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestEditChatCreator, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestEditChatCreator obj)
    {
        var channelId = await ownershipTransferService.ResolvePeerToChannelIdAsync(input, obj.Peer);
        return await ownershipTransferService.TransferOwnershipAsync(input, channelId, obj.UserId, obj.Password);
    }
}
