using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Mentions;
using System.Linq;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;
/// <summary>
/// Delete messages in a <a href="https://corefork.telegram.org/api/channel">channel/supergroup</a>
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 406 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 420 FROZEN_METHOD_INVALID The current account is <a href="https://corefork.telegram.org/api/auth#frozen-accounts">frozen</a>, and thus cannot execute the specified action.
/// 403 MESSAGE_DELETE_FORBIDDEN You can't delete one of the messages you tried to delete, most likely because it is a service message.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.deleteMessages"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class DeleteMessagesHandler(
    ICommandBus commandBus,
    IPtsHelper ptsHelper,
    IQueryProcessor queryProcessor,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IMongoDatabase mongoDatabase,
    IMessageConverterService messageConverterService,
    IMessageAppService messageAppService,
    IMentionCleanupService mentionCleanupService,
    MyTelegram.Services.Services.IObjectMessageSender objectMessageSender,
    IChannelInputResolver channelInputResolver)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestDeleteMessages, MyTelegram.Schema.Messages.IAffectedMessages>
{
    protected override async Task<IAffectedMessages> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Channels.RequestDeleteMessages obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);

        if (obj.Id.Count > 100)
        {
            RpcErrors.RpcErrors400.LimitInvalid.ThrowRpcError();
        }

        var channelReadModel = await channelAppService.GetAsync((long?)channelId);
        channelReadModel.ThrowExceptionIfChannelDeleted();

        var requestedIds = obj.Id.Where(id => id > 0).Distinct().ToList();
        // Messages that do not exist (anymore) are skipped, deleting them again would never complete
        IReadOnlyCollection<IMessageReadModel> messages = requestedIds.Count == 0
            ? []
            : await queryProcessor.ProcessAsync(new GetMessagesByIdListQuery(
                requestedIds.Select(id => MessageId.Create(channelId, id).Value).ToList()));

        if (messages.Count > 0)
        {
            await EnsureMessagesCanBeDeletedAsync(input.UserId, channelReadModel!, messages);

            var ids = messages.Select(p => p.MessageId).ToList();

            // Create admin log entries immediately
            foreach (var msg in messages)
            {
                var message = messageConverterService.ToMessage(input.UserId, msg, layer: input.Layer);
                await AdminLogHelper.LogDeleteMessage(mongoDatabase, channelId, input.UserId, message);
            }

            // Read models are gone once the delete command lands, so the mention counters of
            // everyone mentioned in them have to be settled while the messages still exist.
            await mentionCleanupService.OnMessagesDeletedAsync(messages);

            // Delete channel post message: delete all repies
            // Delete forwarded post message: update post message channelId to 777
            IReadOnlyCollection<int>? repliesMessageIds = null;
            long? discussionGroupChannelId = null;
            var newTopMessageId = await queryProcessor.ProcessAsync(new GetTopMessageIdQuery(channelId, ids));
            int? newTopMessageIdForDiscussionGroup = null;
            if (channelReadModel!.Broadcast && channelReadModel.LinkedChatId.HasValue)
            {
                discussionGroupChannelId = channelReadModel.LinkedChatId;
                repliesMessageIds = await queryProcessor.ProcessAsync(new GetCommentsMessageIdListQuery(channelReadModel.ChannelId, ids));
                if (repliesMessageIds.Count > 0)
                {
                    newTopMessageIdForDiscussionGroup = await queryProcessor.ProcessAsync(new GetTopMessageIdQuery(channelReadModel.LinkedChatId.Value, repliesMessageIds.ToList()));
                }
            }

            // Refund any approved-but-not-settled suggested posts that are being deleted now.
            // The published post lives in the broadcast channel; settlements are keyed by PublishedChannelMsgId.
            await SuggestedPostRefundHelper.TryRefundOnPublishedDeleteAsync(
                mongoDatabase,
                messageAppService,
                queryProcessor,
                broadcastChannelId: channelId,
                publishedMsgIds: ids,
                actorUserId: input.UserId,
                objectMessageSender: objectMessageSender);

            await FactCheckHelper.DeleteManyAsync(mongoDatabase, channelId, ids);

            // Pass null for messagesToLog - will read from deleted_messages_temp instead
            var command = new StartDeleteChannelMessagesCommand(
                TempId.New,
                input.ToRequestInfo(),
                channelId,
                ids,
                newTopMessageId,
                newTopMessageIdForDiscussionGroup,
                discussionGroupChannelId,
                repliesMessageIds,
                null);
            await commandBus.PublishAsync(command);

            return null !;
        }

        // Channel messages use the channel pts
        var pts = ptsHelper.GetCachedPts(channelId);
        return new TAffectedMessages
        {
            Pts = pts,
            PtsCount = 0
        };
    }

    private async Task EnsureMessagesCanBeDeletedAsync(
        long userId,
        IChannelReadModel channelReadModel,
        IReadOnlyCollection<IMessageReadModel> messages)
    {
        var channelId = channelReadModel.ChannelId;
        var canDeleteMessages = await channelAdminRightsChecker.HasChatAdminRightAsync(channelId, userId, p => p.DeleteMessages);
        bool? canPostMessages = null;

        foreach (var message in messages)
        {
            // The first message (channel created/migrated) cannot be deleted via channels.deleteMessages
            if (message.MessageId == 1 || message.MessageActionType is MessageActionType.ChannelCreate)
            {
                RpcErrors.RpcErrors403.MessageDeleteForbidden.ThrowRpcError();
            }

            if (canDeleteMessages)
            {
                continue;
            }

            // Without the delete_messages right only own messages can be deleted
            if (message.SenderUserId != userId)
            {
                RpcErrors.RpcErrors403.MessageDeleteForbidden.ThrowRpcError();
            }

            // Channel posts are sent as the channel, deleting them needs the post_messages right
            if (channelReadModel.Broadcast || message.Post)
            {
                canPostMessages ??= await channelAdminRightsChecker.HasChatAdminRightAsync(channelId, userId, p => p.PostMessages);
                if (!canPostMessages.Value)
                {
                    RpcErrors.RpcErrors403.MessageDeleteForbidden.ThrowRpcError();
                }
            }
        }
    }
}