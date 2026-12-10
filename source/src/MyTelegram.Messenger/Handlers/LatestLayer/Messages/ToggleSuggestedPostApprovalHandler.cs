using MongoDB.Driver;
using MyTelegram.Domain.Shared;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.Scheduled;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Approve or reject a <a href="https://corefork.telegram.org/api/suggested-posts">suggested post »</a>.
/// Possible errors
/// Code Type Description
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.toggleSuggestedPostApproval"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class ToggleSuggestedPostApprovalHandler(
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IMessageAppService messageAppService,
    IChannelAppService channelAppService,
    IMongoDatabase mongoDatabase,
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IMessageEncryptionHelper messageEncryptionHelper,
    IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestToggleSuggestedPostApproval, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestToggleSuggestedPostApproval obj)
    {
        var monoforumPeer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (monoforumPeer == null || monoforumPeer.PeerType != PeerType.Channel)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var monoforum = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(monoforumPeer!.PeerId));
        if (monoforum == null || !monoforum.IsMonoforum || !monoforum.LinkedMonoforumId.HasValue)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var broadcastChannel = await channelAppService.GetAsync((long?)monoforum!.LinkedMonoforumId!.Value);
        if (broadcastChannel == null || !broadcastChannel.Broadcast)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var suggestionMessage = await queryProcessor.ProcessAsync(
            new GetMessageByIdQuery(MessageId.Create(monoforumPeer.PeerId, obj.MsgId).Value));

        if (suggestionMessage?.SuggestedPost is not TSuggestedPost suggested)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
            return null!;
        }

        if (!SuggestedPostHelper.IsSuggestionPending(suggested))
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var topicPeer = suggestionMessage.SavedPeerId;
        if (topicPeer == null || topicPeer.PeerType != PeerType.User)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        // Determine who authored the suggestion:
        // - Channel counter-offer / unprompted channel suggestion: SendAs is PeerChannel(broadcastChannel)
        // - Regular user suggestion: SendAs is null (or PeerUser)
        var isFromChannel = suggestionMessage.SendAs is { PeerType: PeerType.Channel };
        long publisherUserId;

        if (isFromChannel)
        {
            // Only the topic owner (the user) may approve or reject a post suggested by the channel.
            if (input.UserId != topicPeer!.PeerId)
            {
                RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();
            }

            // Pick a valid channel publisher (preferring the suggesting admin if they still hold PostMessages).
            publisherUserId = MonoforumAccessHelper.CanPostToBroadcastChannel(broadcastChannel, suggestionMessage.SenderUserId)
                ? suggestionMessage.SenderUserId
                : broadcastChannel!.CreatorId;
        }
        else
        {
            // Regular user cannot approve or decline their own suggestion (matches TDLib !m->is_outgoing).
            if (input.UserId == topicPeer!.PeerId)
            {
                RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();
            }

            if (obj.Reject)
            {
                if (!MonoforumAccessHelper.CanManageDirectMessages(broadcastChannel, input.UserId))
                {
                    RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();
                }
            }
            else
            {
                // Approving publishes to the broadcast channel, so both ManageDirectMessages and PostMessages are required.
                if (!MonoforumAccessHelper.CanApproveSuggestedPost(broadcastChannel, input.UserId))
                {
                    RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();
                }
            }

            publisherUserId = input.UserId;
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int? effectiveScheduleDate = null;
        var shouldSchedule = false;

        if (obj.Reject)
        {
            if (!string.IsNullOrEmpty(obj.RejectComment) &&
                obj.RejectComment.Length > SuggestedPostHelper.MaxRejectCommentLength)
            {
                RpcErrors.RpcErrors400.MessageTooLong.ThrowRpcError();
            }
        }
        else
        {
            if (obj.ScheduleDate.HasValue)
            {
                SuggestedPostHelper.ValidateScheduleDateRangeOrThrow(obj.ScheduleDate.Value, now, appConfigHelper);
                effectiveScheduleDate = obj.ScheduleDate.Value;
            }
            else if (suggested.ScheduleDate.HasValue)
            {
                if (suggested.ScheduleDate.Value < now - SuggestedPostHelper.MaxPastScheduleAgeSeconds)
                {
                    RpcErrors.RpcErrors400.ScheduleDateInvalid.ThrowRpcError();
                }

                effectiveScheduleDate = suggested.ScheduleDate.Value;
            }

            shouldSchedule = effectiveScheduleDate.HasValue &&
                             !ScheduledMessageRules.ShouldSendImmediately(effectiveScheduleDate.Value, now);
        }

        var settlementsCol = mongoDatabase.GetCollection<SuggestedPostSettlementDocument>(
            SuggestedPostRefundHelper.SettlementsCollection);
        var settlementId = SuggestedPostSettlementDocument.BuildId(monoforumPeer.PeerId, obj.MsgId);

        var ageMinSeconds = SuggestedPostHelper.GetAgeMinSeconds(appConfigHelper);
        var (currency, grossAmount, isPaid) = ExtractPrice(suggested.Price);
        var (netWhole, netNanos, commissionPermille) = isPaid
            ? SuggestedPostHelper.CalculateNetProceeds(currency, grossAmount, appConfigHelper)
            : (0L, 0, 0);

        // Atomic claim prevents concurrent double-approval / double-charging / double-publishing.
        var claimDoc = new SuggestedPostSettlementDocument
        {
            Id = settlementId,
            MonoforumChannelId = monoforumPeer.PeerId,
            BroadcastChannelId = broadcastChannel!.ChannelId,
            OriginalMsgId = obj.MsgId,
            AuthorUserId = topicPeer!.PeerId,
            ApproverUserId = input.UserId,
            PublisherUserId = publisherUserId,
            Currency = currency,
            Amount = grossAmount,
            GrossAmount = grossAmount,
            NetAmount = netWhole,
            NetNanos = netNanos,
            CommissionPermille = commissionPermille,
            ApprovedAt = now,
            ScheduledFor = shouldSchedule ? effectiveScheduleDate : null,
            AgeMinSeconds = ageMinSeconds,
            Status = SuggestedPostSettlementDocument.StatusClaiming,
        };

        try
        {
            await settlementsCol.InsertOneAsync(claimDoc);
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        // Who sends the approval/rejection service message:
        // - Admin acting on user suggestion -> broadcast channel (SendAs = broadcastChannel)
        // - User acting on channel suggestion -> user (SendAs = null)
        var serviceMessageSendAs = isFromChannel ? null : broadcastChannel.ChannelId.ToChannelPeer();

        if (obj.Reject)
        {
            await settlementsCol.UpdateOneAsync(
                Builders<SuggestedPostSettlementDocument>.Filter.Eq(x => x.Id, settlementId),
                Builders<SuggestedPostSettlementDocument>.Update.Set(
                    x => x.Status, SuggestedPostSettlementDocument.StatusRejected));

            var rejectedPost = SuggestedPostHelper.CreateSanitized(
                suggested.Price, suggested.ScheduleDate, accepted: false, rejected: true);
            await commandBus.PublishAsync(new UpdateSuggestedPostCommand(
                MessageId.Create(monoforumPeer.PeerId, obj.MsgId),
                input.ToRequestInfo() with { ReqMsgId = 0, RequestId = Guid.NewGuid() },
                rejectedPost));

            var rejectServiceInput = new SendMessageInput(
                input.ToRequestInfo(),
                input.UserId,
                monoforumPeer,
                string.Empty,
                Random.Shared.NextInt64(),
                inputReplyTo: new TInputReplyToMessage { ReplyToMsgId = obj.MsgId },
                sendMessageType: SendMessageType.MessageService,
                messageType: MessageType.Text,
                messageAction: SuggestedPostHelper.BuildApprovalAction(
                    suggested, rejected: true, balanceTooLow: false, obj.RejectComment, effectivePublishDate: null),
                sendAs: serviceMessageSendAs,
                savedPeerId: topicPeer);

            await messageAppService.SendMessageAsync([rejectServiceInput]);
            return null!;
        }

        // Approval path: debit payer (always the topic owner) into escrow BEFORE publishing.
        string? transactionId = null;
        if (isPaid)
        {
            var debited = currency == ChannelRevenueHelper.TonCurrency
                ? await TonBalanceHelper.TryDebitAsync(mongoDatabase, topicPeer.PeerId, grossAmount)
                : await StarsBalanceHelper.TryDebitAsync(mongoDatabase, topicPeer.PeerId, grossAmount);

            if (!debited)
            {
                // Release the claim so approval can be retried after the payer tops up their balance.
                await settlementsCol.DeleteOneAsync(
                    Builders<SuggestedPostSettlementDocument>.Filter.Eq(x => x.Id, settlementId));

                var lowBalanceInput = new SendMessageInput(
                    input.ToRequestInfo(),
                    input.UserId,
                    monoforumPeer,
                    string.Empty,
                    Random.Shared.NextInt64(),
                    inputReplyTo: new TInputReplyToMessage { ReplyToMsgId = obj.MsgId },
                    sendMessageType: SendMessageType.MessageService,
                    messageType: MessageType.Text,
                    messageAction: SuggestedPostHelper.BuildApprovalAction(
                        suggested, rejected: false, balanceTooLow: true, rejectComment: null, effectivePublishDate: null),
                    sendAs: serviceMessageSendAs,
                    savedPeerId: topicPeer);

                await messageAppService.SendMessageAsync([lowBalanceInput]);
                return null!;
            }

            // Record payer outbound ledger row with TDLib-recognized Suggested Post shape.
            // Channel revenue is NOT credited yet; it stays in escrow until PublishedAt + age_min.
            if (currency == ChannelRevenueHelper.TonCurrency)
            {
                transactionId = await TonBalanceHelper.AddTransactionAsync(
                    mongoDatabase,
                    topicPeer.PeerId,
                    -grossAmount,
                    peerChannelId: broadcastChannel.ChannelId,
                    title: SuggestedPostHelper.TransactionTitle,
                    paidMessages: 1);
            }
            else
            {
                transactionId = await StarsBalanceHelper.AddTransactionAsync(
                    mongoDatabase,
                    topicPeer.PeerId,
                    -grossAmount,
                    peerChannelId: broadcastChannel.ChannelId,
                    title: SuggestedPostHelper.TransactionTitle,
                    paidMessages: 1);
            }
        }

        // Publish immediately or enqueue into the broadcast channel's schedule queue.
        var allocatedChannelMsgId = await idGenerator.NextIdAsync(IdType.MessageId, broadcastChannel.ChannelId);
        var postText = DecryptIfNeeded(suggestionMessage);
        var postMedia = suggestionMessage.Media2 ?? suggestionMessage.Media?.ToTObject<IMessageMedia>();
        var paidStars = isPaid && currency == ChannelRevenueHelper.StarsCurrency;
        var paidTon = isPaid && currency == ChannelRevenueHelper.TonCurrency;

        var publishRequestInfo = input.ToRequestInfo() with
        {
            ReqMsgId = 0,
            UserId = publisherUserId,
            RequestId = Guid.NewGuid()
        };

        var publishInput = new SendMessageInput(
            publishRequestInfo,
            senderUserId: publisherUserId,
            toPeer: new Peer(PeerType.Channel, broadcastChannel.ChannelId),
            message: postText,
            randomId: Random.Shared.NextInt64(),
            entities: suggestionMessage.Entities2,
            media: postMedia,
            sendMessageType: postMedia == null ? SendMessageType.Text : SendMessageType.Media,
            messageType: suggestionMessage.MessageType,
            replyMarkup: suggestionMessage.ReplyMarkup2,
            scheduleDate: shouldSchedule ? effectiveScheduleDate : null,
            invertMedia: suggestionMessage.InvertMedia,
            messageId: shouldSchedule ? null : allocatedChannelMsgId,
            fwdHeader: suggestionMessage.FwdHeader)
        {
            PaidSuggestedPostStars = paidStars,
            PaidSuggestedPostTon = paidTon,
            ScheduledMessageId = shouldSchedule ? allocatedChannelMsgId : null,
            IsServerScheduledSuggestedPost = shouldSchedule
        };

        try
        {
            await messageAppService.SendMessageAsync([publishInput]);
        }
        catch
        {
            // Roll back payer debit and release claim if broadcast publication failed.
            if (isPaid)
            {
                if (currency == ChannelRevenueHelper.TonCurrency)
                {
                    await TonBalanceHelper.AddBalanceAsync(mongoDatabase, topicPeer.PeerId, grossAmount);
                    await TonBalanceHelper.AddTransactionAsync(
                        mongoDatabase,
                        topicPeer.PeerId,
                        grossAmount,
                        refund: true,
                        peerChannelId: broadcastChannel.ChannelId,
                        title: SuggestedPostHelper.TransactionTitle,
                        paidMessages: 1,
                        transactionId: transactionId);
                }
                else
                {
                    await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, topicPeer.PeerId, grossAmount);
                    await StarsBalanceHelper.AddTransactionAsync(
                        mongoDatabase,
                        topicPeer.PeerId,
                        grossAmount,
                        refund: true,
                        peerChannelId: broadcastChannel.ChannelId,
                        title: SuggestedPostHelper.TransactionTitle,
                        paidMessages: 1,
                        transactionId: transactionId);
                }
            }

            await settlementsCol.DeleteOneAsync(
                Builders<SuggestedPostSettlementDocument>.Filter.Eq(x => x.Id, settlementId));
            throw;
        }

        // Transition escrow document to its post-publish / post-schedule state.
        var settlementUpdate = Builders<SuggestedPostSettlementDocument>.Update
            .Set(x => x.TransactionId, transactionId);

        if (!isPaid)
        {
            settlementUpdate = settlementUpdate
                .Set(x => x.Status, SuggestedPostSettlementDocument.StatusFreeApproved)
                .Set(x => x.ScheduledChannelMsgId, shouldSchedule ? allocatedChannelMsgId : (int?)null)
                .Set(x => x.PublishedChannelMsgId, shouldSchedule ? (int?)null : allocatedChannelMsgId)
                .Set(x => x.PublishedAt, shouldSchedule ? (int?)null : now);
        }
        else if (shouldSchedule)
        {
            settlementUpdate = settlementUpdate
                .Set(x => x.Status, SuggestedPostSettlementDocument.StatusScheduled)
                .Set(x => x.ScheduledChannelMsgId, allocatedChannelMsgId)
                .Set(x => x.ScheduledFor, effectiveScheduleDate)
                .Set(x => x.PublishedChannelMsgId, null)
                .Set(x => x.PublishedAt, null)
                .Set(x => x.SettleAt, null);
        }
        else
        {
            settlementUpdate = settlementUpdate
                .Set(x => x.Status, SuggestedPostSettlementDocument.StatusPublished)
                .Set(x => x.ScheduledChannelMsgId, null)
                .Set(x => x.PublishedChannelMsgId, allocatedChannelMsgId)
                .Set(x => x.PublishedAt, now)
                .Set(x => x.SettleAt, now + ageMinSeconds);
        }

        await settlementsCol.UpdateOneAsync(
            Builders<SuggestedPostSettlementDocument>.Filter.Eq(x => x.Id, settlementId),
            settlementUpdate);

        if (isPaid)
        {
            if (currency == ChannelRevenueHelper.TonCurrency)
            {
                await BalancePushHelper.PushTonBalanceAsync(objectMessageSender, mongoDatabase, topicPeer.PeerId);
            }
            else
            {
                await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, topicPeer.PeerId);
            }
        }

        // Update original suggestion message via EventFlow so read model stays authoritative and
        // updateEditChannelMessage reaches both sides immediately.
        var acceptedPost = SuggestedPostHelper.CreateSanitized(
            suggested.Price,
            obj.ScheduleDate ?? suggested.ScheduleDate,
            accepted: true,
            rejected: false);
        await commandBus.PublishAsync(new UpdateSuggestedPostCommand(
            MessageId.Create(monoforumPeer.PeerId, obj.MsgId),
            input.ToRequestInfo() with { ReqMsgId = 0, RequestId = Guid.NewGuid() },
            acceptedPost));

        // Emit approval service message; for immediate publication stamp actual publish time so
        // tdesktop/tweb/telegram-tt/Android all render the timestamp cleanly instead of 1970-01-01.
        var approvalDisplayDate = shouldSchedule ? effectiveScheduleDate!.Value : now;
        var approvalServiceInput = new SendMessageInput(
            input.ToRequestInfo(),
            input.UserId,
            monoforumPeer,
            string.Empty,
            Random.Shared.NextInt64(),
            inputReplyTo: new TInputReplyToMessage { ReplyToMsgId = obj.MsgId },
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: SuggestedPostHelper.BuildApprovalAction(
                suggested, rejected: false, balanceTooLow: false, rejectComment: null, effectivePublishDate: approvalDisplayDate),
            sendAs: serviceMessageSendAs,
            savedPeerId: topicPeer);

        await messageAppService.SendMessageAsync([approvalServiceInput]);
        return null!;
    }

    private string DecryptIfNeeded(IMessageReadModel message)
    {
        if (!string.IsNullOrEmpty(message.Message))
        {
            return message.Message;
        }

        if (message.EncryptedData is { Length: > 0 })
        {
            return messageEncryptionHelper.Decrypt(message.OwnerPeerId, message.MessageId, message.EncryptedData.Value);
        }

        return string.Empty;
    }

    private static (string Currency, long GrossAmount, bool IsPaid) ExtractPrice(IStarsAmount? price)
    {
        return price switch
        {
            TStarsAmount { Amount: > 0 } stars => (ChannelRevenueHelper.StarsCurrency, stars.Amount, true),
            TStarsTonAmount { Amount: > 0 } ton => (ChannelRevenueHelper.TonCurrency, ton.Amount, true),
            _ => ("free", 0L, false)
        };
    }
}
