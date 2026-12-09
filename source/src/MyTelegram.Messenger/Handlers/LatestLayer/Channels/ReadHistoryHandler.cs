using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;
/// <summary>
/// Mark <a href="https://corefork.telegram.org/api/channel">channel/supergroup</a> history as read
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 406 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.readHistory"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ReadHistoryHandler(
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IChannelInputResolver channelInputResolver) : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestReadHistory, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Channels.RequestReadHistory obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        var messageReadModel = await queryProcessor.ProcessAsync(new GetMessageByIdQuery(MessageId.Create(channelId, obj.MaxId).Value));
        if (messageReadModel == null)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var dialogReadModel = await queryProcessor.ProcessAsync(new GetDialogByIdQuery(DialogId.Create(input.UserId, channelId.ToChannelPeer()).Value));
        if (dialogReadModel == null)
        {
            return new TBoolTrue();
        }

        if (dialogReadModel!.ReadInboxMaxId >= obj.MaxId)
        {
            return new TBoolFalse();
        }

        var command = new UpdateReadChannelInboxCommand(DialogId.Create(input.UserId, PeerType.Channel, channelId), input.ToRequestInfo(), messageReadModel!.SenderUserId, obj.MaxId);
        await commandBus.PublishAsync(command);
        return null!;
    }
}