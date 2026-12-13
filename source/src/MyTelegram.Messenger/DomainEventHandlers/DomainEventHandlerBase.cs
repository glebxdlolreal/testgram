using EventFlow.Aggregates.ExecutionResults;
using EventFlow.Commands;
using EventFlow.Exceptions;
using MyTelegram.Domain.Aggregates.RpcResult;
using MyTelegram.Domain.Aggregates.Updates;

namespace MyTelegram.Messenger.DomainEventHandlers;

public abstract class DomainEventHandlerBase(
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IAckCacheService ackCacheService
)
{
    protected Task AddRpcGlobalSeqNoForAuthKeyIdAsync(
        long reqMsgId,
        long selfUserId,
        long globalSeqNo
    )
    {
        return ackCacheService.AddRpcPtsToCacheAsync(
            reqMsgId,
            0,
            globalSeqNo,
            new Peer(PeerType.User, selfUserId)
        );
    }

    protected async Task PushUpdatesToChannelMemberAsync(
        Peer senderPeer,
        Peer channelPeer,
        IUpdates updates,
        long? excludeAuthKeyId = null,
        long? excludeUserId = null,
        long? onlySendToUserId = null,
        long? onlySendToThisAuthKeyId = null,
        UpdatesType updatesType = UpdatesType.Updates,
        int pts = 0,
        bool skipSaveUpdates = false
    )
    {
        var globalSeqNo = 0L;
        if (!skipSaveUpdates)
        {
            globalSeqNo = await SavePushUpdatesAsync(
                channelPeer.PeerId,
                updates,
                pts,
                excludeAuthKeyId,
                excludeUserId,
                onlySendToUserId,
                onlySendToThisAuthKeyId,
                [senderPeer.PeerId],
                updatesType: updatesType
            );
        }

        await objectMessageSender.PushMessageToPeerAsync(
            channelPeer,
            updates,
            excludeAuthKeyId,
            excludeUserId,
            onlySendToUserId,
            onlySendToThisAuthKeyId,
            pts,
            globalSeqNo: globalSeqNo
        );
    }

    protected async Task PushUpdatesToChannelSingleMemberAsync(
        long channelId,
        Peer channelMemberPeer,
        IUpdates updates,
        long? excludeAuthKeyId = null,
        long? excludeUserId = null,
        long? onlySendToUserId = null,
        long? onlySendToThisAuthKeyId = null,
        int pts = 0,
        UpdatesType updatesType = UpdatesType.Updates,
        long? senderUserId = null
    )
    {
        var globalSeqNo = await SavePushUpdatesAsync(
            channelId,
            updates,
            pts,
            excludeAuthKeyId,
            excludeUserId,
            onlySendToUserId,
            onlySendToThisAuthKeyId,
            updatesType: updatesType
        );
        await objectMessageSender.PushMessageToPeerAsync(
            channelMemberPeer,
            updates,
            excludeAuthKeyId,
            excludeUserId,
            onlySendToUserId,
            onlySendToThisAuthKeyId,
            pts,
            globalSeqNo: globalSeqNo
        );
    }

    protected async Task PushUpdatesToPeerAsync(
        Peer toPeer,
        IUpdates updates,
        long? excludeAuthKeyId = null,
        long? excludeUserId = null,
        long? onlySendToUserId = null,
        long? onlySendToThisAuthKeyId = null,
        int pts = 0,
        UpdatesType updatesType = UpdatesType.Updates,
        long? senderUserId = null,
        bool skipSaveUpdates = false,
        PushData? pushData = null,
        List<long>? excludeUserIds = null
    )
    {
        long globalSeqNo = 0;
        List<long>? users = null;
        List<long>? chats = null;
        if (toPeer.PeerType == PeerType.User)
        {
            users = [toPeer.PeerId];
            if (senderUserId.HasValue)
            {
                users.Add(senderUserId.Value);
            }
        }
        else if (toPeer.PeerType == PeerType.Channel || toPeer.PeerType == PeerType.Chat)
        {
            chats = [toPeer.PeerId];
        }

        if (!skipSaveUpdates)
        {
            globalSeqNo = await SavePushUpdatesAsync(
                toPeer.PeerId,
                updates,
                pts,
                excludeAuthKeyId,
                excludeUserId,
                onlySendToUserId,
                onlySendToThisAuthKeyId,
                users,
                chats,
                updatesType
            );
        }

        await objectMessageSender.PushMessageToPeerAsync(
            toPeer,
            updates,
            excludeAuthKeyId,
            excludeUserId,
            onlySendToUserId,
            onlySendToThisAuthKeyId,
            pts,
            globalSeqNo: globalSeqNo,
            pushData: pushData,
            excludeUserIds: excludeUserIds
        );
    }

    protected Task ReplyRpcResultToSenderAsync(
        RequestInfo requestInfo,
        Peer toPeer,
        IUpdates updates,
        long selfUserId,
        int pts
    )
    {
        return SendRpcMessageToClientAsync(requestInfo, updates, selfUserId, pts, toPeer.PeerType);
    }

    protected async Task<long> SavePushUpdatesAsync(
        long ownerPeerId,
        IUpdates updates,
        int pts,
        long? excludeAuthKeyId = null,
        long? excludeUserId = null,
        long? onlySendToUserId = null,
        long? onlySendToThisAuthKeyId = null,
        List<long>? users = null,
        List<long>? chats = null,
        UpdatesType updatesType = UpdatesType.Updates,
        int? messageId = null,
        ChannelSendConfirmation? channelSend = null
    )
    {
        var userIds = users;
        var chatIds = chats;
        var date = DateTime.UtcNow.ToTimestamp();
        IUpdate[]? allUpdates = null;
        switch (updates)
        {
            case TUpdates updates1:
                allUpdates = updates1.Updates.ToArray();
                date = updates1.Date;
                if (updates1.Users.Count > 0)
                {
                    userIds ??= [];
                    userIds.AddRange(updates1.Users.Select(p => p.Id));
                }

                if (updates1.Chats.Count > 0)
                {
                    chatIds ??= [];
                    chatIds.AddRange(updates1.Chats.Select(p => p.Id));
                }

                var newMessageCount = 0;
                foreach (var update in updates1.Updates)
                {
                    if (update is TUpdateMessageID updateMessageId)
                    {
                        messageId ??= updateMessageId.Id;
                    }
                    else if (update is TUpdateNewMessage updateNewMessage)
                    {
                        messageId ??= updateNewMessage.Message.Id;
                        newMessageCount++;
                    }
                    else if (update is TUpdateNewChannelMessage updateNewChannelMessage)
                    {
                        messageId ??= updateNewChannelMessage.Message.Id;
                        newMessageCount++;
                    }
                }

                // Grouped albums carry multiple TUpdateNew*Message entries inside a single TUpdates.
                // Persist them as UpdatesType.Updates so getDifference/getChannelDifference replays
                // every message in the album rather than only the first MessageId.
                if (newMessageCount > 1 && updatesType == UpdatesType.NewMessages)
                {
                    updatesType = UpdatesType.Updates;
                }

                break;
            case TUpdateShort updateShort:
                date = updateShort.Date;
                allUpdates = [updateShort.Update];
                break;
            case TUpdateShortChatMessage updateShortChatMessage:
                date = updateShortChatMessage.Date;
                messageId = updateShortChatMessage.Id;
                updatesType = UpdatesType.NewMessages;

                break;
            case TUpdateShortMessage updateShortMessage:
                date = updateShortMessage.Date;
                messageId = updateShortMessage.Id;
                updatesType = UpdatesType.NewMessages;
                break;
            case TUpdateShortSentMessage updateShortSentMessage:
                date = updateShortSentMessage.Date;
                messageId = updateShortSentMessage.Id;
                updatesType = UpdatesType.NewMessages;
                break;
            case TUpdatesTooLong:
                return 0;
        }

        var globalSeqNo = await idGenerator.NextLongIdAsync(IdType.GlobalSeqNo);

        var command = new CreateUpdatesCommand(
            UpdatesId.New,
            ownerPeerId,
            excludeAuthKeyId,
            excludeUserId,
            onlySendToUserId,
            onlySendToThisAuthKeyId,
            updatesType,
            pts,
            messageId,
            date,
            globalSeqNo,
            allUpdates,
            userIds,
            chatIds,
            channelSend
        );

        try
        {
            await commandBus.PublishAsync(command);
        }
        catch (DuplicateOperationException)
        {
            // Safe to ignore duplicate replay
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning(
                "SavePushUpdatesAsync failed for ownerPeerId={0}, pts={1}, globalSeqNo={2}: {3}",
                ownerPeerId,
                pts,
                globalSeqNo,
                ex.Message);
        }

        return globalSeqNo;
    }

    protected async Task PushMessageToPeerAsync<TData>(
        Peer toPeer,
        TData data,
        long? excludeAuthKeyId = null,
        long? excludeUserId = null,
        long? onlySendToUserId = null,
        long? onlySendToThisAuthKeyId = null,
        int pts = 0,
        UpdatesType updatesType = UpdatesType.Updates,
        long channelId = 0,
        PushData? pushData = null,
        List<long>? excludeUserIds = null
    )
        where TData : IObject
    {
        var globalSeqNo = 0L;
        if (data is IUpdates updates)
        {
            List<long>? users = null;
            List<long>? chats = null;
            if (toPeer.PeerType == PeerType.User)
            {
                users = [toPeer.PeerId];
            }
            else if (toPeer.PeerType == PeerType.Channel || toPeer.PeerType == PeerType.Chat)
            {
                chats = [toPeer.PeerId];
            }

            globalSeqNo = await SavePushUpdatesAsync(
                toPeer.PeerId,
                updates,
                pts,
                excludeAuthKeyId,
                excludeUserId,
                onlySendToUserId,
                onlySendToThisAuthKeyId,
                users,
                chats,
                updatesType
            );
        }
        await objectMessageSender.PushMessageToPeerAsync(
            toPeer,
            data,
            excludeAuthKeyId,
            excludeUserId,
            onlySendToUserId,
            onlySendToThisAuthKeyId,
            pts,
            globalSeqNo: globalSeqNo,
            pushData: pushData,
            excludeUserIds: excludeUserIds
        );
    }

    protected Task PushMessageToAuthKeyIdAsync<TData>(
        Peer toPeer,
        TData data,
        long authKeyId,
        int? qts = null,
        UpdatesType updatesType = UpdatesType.Updates
    )
        where TData : IObject
    {
        return objectMessageSender.PushMessageToPeerAsync(
            toPeer,
            data,
            onlySendToThisAuthKeyId: authKeyId,
            qts: qts
        );
    }

    protected async Task ReplyRpcMessageAndNotifySelfOtherDevicesAsync(
        RequestInfo requestInfo,
        IUpdates updates,
        int pts = 0,
        UpdatesType updatesType = UpdatesType.Updates,
        PeerType toPeerType = PeerType.User
    )
    {
        await SendRpcMessageToClientAsync(
            requestInfo,
            updates,
            requestInfo.UserId,
            pts,
            toPeerType
        );
        await PushUpdatesToPeerAsync(
            requestInfo.UserId.ToUserPeer(),
            updates,
            requestInfo.PermAuthKeyId,
            pts: pts,
            updatesType: updatesType
        );
    }

    protected async Task SendRpcMessageToClientAsync<TData>(
        RequestInfo requestInfo,
        TData data,
        long selfUserId = 0,
        int pts = 0,
        PeerType toPeerType = PeerType.User
    )
        where TData : IObject
    {
        if (requestInfo.ReqMsgId == 0)
        {
            return;
        }

        if (pts > 0 && selfUserId != 0 && toPeerType != PeerType.Channel)
        {
            await ackCacheService.AddRpcPtsToCacheAsync(
                requestInfo.ReqMsgId,
                pts,
                0,
                new Peer(PeerType.User, selfUserId)
            );
        }

        await objectMessageSender.SendRpcMessageToClientAsync(requestInfo, data);
        if (!requestInfo.IsSubRequest)
        {
            var serialized = data.ToBytes();
            _ = SaveRpcResultBackgroundAsync(requestInfo, serialized);
        }
    }

    protected Task UpdateSelfGlobalSeqNoAfterSendChannelMessageAsync(
        long userId,
        long globalSeqNo,
        long permAuthKeyId = 0)
    {
        if (userId == 0 || globalSeqNo == 0)
        {
            return Task.CompletedTask;
        }

        var updateGlobalSeqNoCommand = new UpdateGlobalSeqNoCommand(
            PtsId.Create(userId),
            userId,
            0,
            globalSeqNo
        );
        _ = PublishBackgroundCommandWithRetryAsync(updateGlobalSeqNoCommand);

        if (permAuthKeyId != 0)
        {
            // session-server:1.49.237+ no longer sends ACK callbacks back to Messenger, so advance
            // the sending device's PtsForAuthKeyId GlobalSeqNo directly while leaving other devices'
            // cursors untouched so offline devices still receive the channel update via getDifference.
            var updateAuthKeySeqNoCommand = new UpdatePtsForAuthKeyIdCommand(
                PtsId.Create(userId, permAuthKeyId),
                userId,
                permAuthKeyId,
                pts: 0,
                changedUnreadCount: 0,
                globalSeqNo: globalSeqNo);
            _ = PublishBackgroundCommandWithRetryAsync(updateAuthKeySeqNoCommand);
        }

        return Task.CompletedTask;
    }

    private async Task SaveRpcResultBackgroundAsync(
        RequestInfo requestInfo,
        byte[] serializedData
    )
    {
        var command = new CreateRpcResultCommand(
            RpcResultId.Create(requestInfo.UserId, requestInfo.ReqMsgId),
            requestInfo,
            serializedData);

        await PublishBackgroundCommandAsync(command).ConfigureAwait(false);
    }

    private async Task PublishBackgroundCommandWithRetryAsync<TAggregate, TIdentity, TExecutionResult>(
        ICommand<TAggregate, TIdentity, TExecutionResult> command)
        where TAggregate : IAggregateRoot<TIdentity>
        where TIdentity : IIdentity
        where TExecutionResult : IExecutionResult
    {
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            try
            {
                await commandBus.PublishAsync(command).ConfigureAwait(false);
                return;
            }
            catch (OptimisticConcurrencyException) when (attempt < 4)
            {
                await Task.Delay(15 * attempt).ConfigureAwait(false);
            }
            catch (DuplicateOperationException)
            {
                return;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[DomainEventHandlerBase] Background command {typeof(ICommand<TAggregate, TIdentity, TExecutionResult>).Name} failed: {ex.Message}");
                return;
            }
        }
    }

    private async Task PublishBackgroundCommandAsync<TAggregate, TIdentity, TExecutionResult>(
        ICommand<TAggregate, TIdentity, TExecutionResult> command)
        where TAggregate : IAggregateRoot<TIdentity>
        where TIdentity : IIdentity
        where TExecutionResult : IExecutionResult
    {
        try
        {
            await commandBus.PublishAsync(command).ConfigureAwait(false);
        }
        catch (DuplicateOperationException)
        {
            // Event delivered more than once (retry), safe to ignore
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning(
                "Background command {0} failed: {1}",
                command.GetType().Name,
                ex.Message);
        }
    }
}
