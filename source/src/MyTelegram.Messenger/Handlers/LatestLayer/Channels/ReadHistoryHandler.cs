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
    IChannelAppService channelAppService,
    IPeerHelper peerHelper,
    IChannelInputResolver channelInputResolver) : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestReadHistory, IBool>
{
    private const int MaxOutboxSenderMessageCount = 200;

    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Channels.RequestReadHistory obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        if (obj.MaxId < 0)
        {
            return new TBoolTrue();
        }

        var dialogReadModel = await queryProcessor.ProcessAsync(new GetDialogByIdQuery(DialogId.Create(input.UserId, channelId.ToChannelPeer()).Value));
        if (dialogReadModel == null)
        {
            return new TBoolTrue();
        }

        var channelReadModel = await channelAppService.GetAsync((long?)channelId);
        channelReadModel.ThrowExceptionIfChannelDeleted();

        // max_id == 0 reads the entire channel history up to the latest message.
        // Positive max_id values may reference deleted messages or lag behind channel history resets;
        // clamp against TopMessageId instead of failing with MESSAGE_ID_INVALID (which causes clients
        // to retry channels.readHistory in a tight loop).
        var topMessageId = channelReadModel!.TopMessageId;
        if (topMessageId <= 0)
        {
            return new TBoolTrue();
        }

        var maxId = obj.MaxId > 0 ? Math.Min(obj.MaxId, topMessageId) : topMessageId;
        if (dialogReadModel.ReadInboxMaxId >= maxId)
        {
            return new TBoolFalse();
        }

        var outboxSenderUserIds = await GetOutboxSenderUserIdsAsync(
            input.UserId,
            channelReadModel!,
            dialogReadModel.ReadInboxMaxId,
            maxId);
        var command = new UpdateReadChannelInboxCommand(
            DialogId.Create(input.UserId, PeerType.Channel, channelId),
            input.ToRequestInfo(),
            outboxSenderUserIds.FirstOrDefault(),
            maxId,
            outboxSenderUserIds);
        await commandBus.PublishAsync(command);
        return null!;
    }

    private async Task<List<long>> GetOutboxSenderUserIdsAsync(
        long readerUserId,
        IChannelReadModel channelReadModel,
        int readInboxMaxId,
        int maxId)
    {
        // Broadcast channels do not track outbox read receipts per sender.
        if (channelReadModel.Broadcast)
        {
            return [];
        }

        var senderUserIds = await queryProcessor.ProcessAsync(
            new GetChannelMessageSenderUserIdsQuery(
                channelReadModel.ChannelId,
                readInboxMaxId,
                maxId,
                MaxOutboxSenderMessageCount));

        return senderUserIds
            .Where(p => p != 0 && p != readerUserId && !peerHelper.IsBotUser(p))
            .Distinct()
            .ToList();
    }
}
