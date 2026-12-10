using MyTelegram.Domain.Aggregates.Updates;

namespace MyTelegram.Messenger.Services.Impl;

public sealed class FactCheckUpdatePublisher(
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IPtsHelper ptsHelper,
    IQueryProcessor queryProcessor,
    IMessageConverterService messageConverterService,
    IObjectMessageSender objectMessageSender,
    ILogger<FactCheckUpdatePublisher> logger)
    : IFactCheckUpdatePublisher, ITransientDependency
{
    public async Task<IUpdates> PublishChannelFactCheckUpdateAsync(
        IRequestInput input,
        IChannelReadModel channel,
        IMessageReadModel messageReadModel,
        IFactCheck? factCheck,
        int date,
        CancellationToken cancellationToken = default)
    {
        var callerMessage = messageConverterService.ToMessage(input.UserId, messageReadModel);
        if (callerMessage is not TMessage callerTMessage)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
            return new TUpdates { Updates = [], Users = [], Chats = [], Date = date, Seq = 0 };
        }

        // Fact-checks are attached by independent checkers, never by the channel author, so
        // edit_date must remain untouched.
        callerTMessage.Factcheck = factCheck;

        // Validate broadcast message conversion BEFORE allocating channel PTS so an invalid message
        // never burns a channel PTS without persisting an update.
        var broadcastMessage = messageConverterService.ToMessage(0, messageReadModel);
        if (broadcastMessage is not TMessage broadcastTMessage)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
            return new TUpdates { Updates = [], Users = [], Chats = [], Date = date, Seq = 0 };
        }

        broadcastTMessage.Factcheck = factCheck;

        var channelId = channel.ChannelId;
        var pts = await idGenerator.NextIdAsync(IdType.Pts, channelId, cancellationToken: cancellationToken);
        var globalSeqNo = await idGenerator.NextLongIdAsync(IdType.GlobalSeqNo, cancellationToken: cancellationToken);
        await ptsHelper.IncrementPtsAsync(channelId, pts);

        var broadcastUpdate = new TUpdateEditChannelMessage
        {
            Message = broadcastTMessage,
            Pts = pts,
            PtsCount = 1,
        };

        await PersistAndPushChannelUpdateAsync(
            channelId,
            messageReadModel.MessageId,
            broadcastUpdate,
            pts,
            globalSeqNo,
            date,
            excludeAuthKeyId: input.PermAuthKeyId,
            cancellationToken);

        if (channel.LinkedChatId is > 0)
        {
            await TryPublishDiscussionGroupUpdateAsync(
                channelId,
                channel.LinkedChatId.Value,
                messageReadModel.MessageId,
                factCheck,
                date,
                cancellationToken);
        }

        var callerUpdate = new TUpdateEditChannelMessage
        {
            Message = callerTMessage,
            Pts = pts,
            PtsCount = 1,
        };

        return new TUpdates
        {
            Updates = [callerUpdate],
            Users = [],
            Chats = [],
            Date = date,
            Seq = 0,
        };
    }

    private async Task TryPublishDiscussionGroupUpdateAsync(
        long broadcastChannelId,
        long discussionGroupId,
        int postMessageId,
        IFactCheck? factCheck,
        int date,
        CancellationToken cancellationToken)
    {
        try
        {
            var discussionMessage = await queryProcessor.ProcessAsync(
                new GetDiscussionMessageQuery(true, broadcastChannelId, postMessageId),
                cancellationToken);

            if (discussionMessage == null ||
                discussionMessage.OwnerPeerId != discussionGroupId ||
                discussionMessage.ToPeerId != discussionGroupId)
            {
                return;
            }

            if (messageConverterService.ToMessage(0, discussionMessage) is not TMessage discussionTMessage)
            {
                return;
            }

            discussionTMessage.Factcheck = factCheck;

            var discussionPts = await idGenerator.NextIdAsync(IdType.Pts, discussionGroupId, cancellationToken: cancellationToken);
            var discussionGlobalSeqNo = await idGenerator.NextLongIdAsync(IdType.GlobalSeqNo, cancellationToken: cancellationToken);
            await ptsHelper.IncrementPtsAsync(discussionGroupId, discussionPts);

            var discussionUpdate = new TUpdateEditChannelMessage
            {
                Message = discussionTMessage,
                Pts = discussionPts,
                PtsCount = 1,
            };

            await PersistAndPushChannelUpdateAsync(
                discussionGroupId,
                discussionMessage.MessageId,
                discussionUpdate,
                discussionPts,
                discussionGlobalSeqNo,
                date,
                excludeAuthKeyId: null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to propagate fact-check update for channel {ChannelId} post {MsgId} to discussion group {DiscussionGroupId}",
                broadcastChannelId,
                postMessageId,
                discussionGroupId);
        }
    }

    private async Task PersistAndPushChannelUpdateAsync(
        long channelId,
        int messageId,
        TUpdateEditChannelMessage update,
        int pts,
        long globalSeqNo,
        int date,
        long? excludeAuthKeyId,
        CancellationToken cancellationToken)
    {
        // Durable channel update so offline subscribers calling updates.getChannelDifference
        // recover the fact-check addition/edit/deletion cleanly.
        await commandBus.PublishAsync(
            new CreateUpdatesCommand(
                UpdatesId.New,
                channelId,
                excludeAuthKeyId: null,
                excludeUserId: null,
                onlySendToUserId: null,
                onlySendToThisAuthKeyId: null,
                UpdatesType.Updates,
                pts,
                messageId,
                date,
                globalSeqNo,
                [update],
                users: null,
                chats: [channelId]),
            cancellationToken);

        await commandBus.PublishAsync(
            new UpdatePtsCommand(
                PtsId.Create(channelId),
                channelId,
                0,
                pts,
                globalSeqNo,
                0,
                messageId),
            cancellationToken);

        var updates = new TUpdates
        {
            Updates = [update],
            Users = [],
            Chats = [],
            Date = date,
            Seq = 0,
        };

        await objectMessageSender.PushMessageToPeerAsync(
            channelId.ToChannelPeer(),
            updates,
            excludeAuthKeyId: excludeAuthKeyId,
            pts: pts,
            globalSeqNo: globalSeqNo);
    }
}
