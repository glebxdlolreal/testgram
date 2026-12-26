using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.ActionBar;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Allow a user to send us messages without paying if <a href="https://corefork.telegram.org/api/paid-messages">paid messages »</a> are enabled.
/// Possible errors
/// Code Type Description
/// 400 PARENT_PEER_INVALID The specified <code>parent_peer</code> is invalid.
/// 403 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 UNSUPPORTED <code>require_payment</code> cannot be <em>set</em> by users, only by monoforums: users must instead use the <a href="https://corefork.telegram.org/constructor/inputPrivacyKeyNoPaidMessages">inputPrivacyKeyNoPaidMessages</a> privacy setting to remove a previously added exemption.
/// 400 USER_ID_INVALID The provided user ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.toggleNoPaidMessagesException"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ToggleNoPaidMessagesExceptionHandler(
    IMongoDatabase database,
    IMessageAppService messageAppService,
    IAccessHashHelper2 accessHashHelper,
    IPeerHelper peerHelper,
    IPeerSettingsService peerSettingsService,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IObjectMessageSender objectMessageSender,
    ILogger<ToggleNoPaidMessagesExceptionHandler> logger)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestToggleNoPaidMessagesException, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestToggleNoPaidMessagesException obj)
    {
        if (obj.UserId is null or TInputUserEmpty or TInputUserSelf)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        if (obj.UserId is TInputUser)
        {
            await accessHashHelper.CheckAccessHashAsync(input, obj.UserId);
        }

        var targetPeer = peerHelper.GetPeer(obj.UserId!, input.UserId);
        var targetUserId = targetPeer?.PeerType == PeerType.User ? targetPeer.PeerId : 0;
        if (targetUserId <= 0 || targetUserId == input.UserId)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        var targetUser = await userAppService.GetAsync((long?)targetUserId);
        if (targetUser == null || targetUser.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        // Validate ParentPeer (monoforum): access hash, monoforum channel check, and admin/creator rights.
        IChannelReadModel? monoforum = null;
        long? parentPeerId = null;
        if (obj.ParentPeer != null)
        {
            if (obj.ParentPeer is TInputPeerEmpty)
            {
                RpcErrors.RpcErrors400.ParentPeerInvalid.ThrowRpcError();
            }

            await accessHashHelper.CheckAccessHashAsync(input, obj.ParentPeer);
            var resolvedParent = peerHelper.GetPeer(obj.ParentPeer, input.UserId);
            if (resolvedParent.PeerType != PeerType.Channel || resolvedParent.PeerId <= 0)
            {
                RpcErrors.RpcErrors400.ParentPeerInvalid.ThrowRpcError();
            }

            monoforum = await channelAppService.GetAsync((long?)resolvedParent.PeerId);
            if (monoforum == null || !monoforum.IsMonoforum)
            {
                RpcErrors.RpcErrors400.ParentPeerInvalid.ThrowRpcError();
            }

            await MonoforumAccessHelper.EnsureCanReadAllTopicsAsync(monoforum!, input.UserId, channelAppService);
            parentPeerId = monoforum!.ChannelId;
        }

        // require_payment can only be toggled by monoforums, never in private chats.
        if (obj.RequirePayment && parentPeerId == null)
        {
            logger.LogWarning("User {UserId} tried to set require_payment without parent_peer", input.UserId);
            RpcErrors.RpcErrors400.Unsupported.ThrowRpcError();
        }

        // Refund charged paid-message Stars via real Stars/channel-revenue ledgers (never raw-write eventflow-*).
        if (obj.RefundCharged)
        {
            await RefundChargedMessagesAsync(input, targetUserId, monoforum, parentPeerId);
        }

        // Update exception list
        var exceptionsCol = database.GetCollection<BsonDocument>("paid_messages_exceptions");
        if (parentPeerId.HasValue)
        {
            var monoFilter = Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("ParentPeerId", parentPeerId.Value),
                Builders<BsonDocument>.Filter.Eq("TargetUserId", targetUserId));

            if (obj.RequirePayment)
            {
                await exceptionsCol.DeleteManyAsync(monoFilter);
                logger.LogInformation("Removed monoforum paid messages exception: ChannelId={ChannelId}, TargetUserId={TargetUserId}",
                    parentPeerId.Value, targetUserId);
            }
            else
            {
                var exceptionId = $"exception-monoforum-{parentPeerId.Value}-{targetUserId}";
                var exceptionDoc = new BsonDocument
                {
                    ["_id"] = exceptionId,
                    ["OwnerUserId"] = input.UserId,
                    ["ParentPeerId"] = parentPeerId.Value,
                    ["TargetUserId"] = targetUserId,
                    ["CreatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                };
                await exceptionsCol.ReplaceOneAsync(
                    Builders<BsonDocument>.Filter.Eq("_id", exceptionId),
                    exceptionDoc,
                    new ReplaceOptions { IsUpsert = true });
                logger.LogInformation("Added monoforum paid messages exception: ChannelId={ChannelId}, TargetUserId={TargetUserId}",
                    parentPeerId.Value, targetUserId);
            }

            // Emit TUpdateMonoForumNoPaidException to the monoforum admins and the affected user.
            var monoUpdate = new TUpdateMonoForumNoPaidException
            {
                ChannelId = parentPeerId.Value,
                SavedPeerId = new TPeerUser { UserId = targetUserId },
                Exception = !obj.RequirePayment
            };
            var updates = new TUpdates
            {
                Updates = [monoUpdate],
                Users = [],
                Chats = [],
                Date = CurrentDate,
                Seq = 0
            };

            var audience = await MonoforumAccessHelper.GetTopicAudienceUserIdsAsync(monoforum!, targetUserId, channelAppService);
            foreach (var recipientUserId in audience)
            {
                await objectMessageSender.PushMessageToPeerAsync(
                    recipientUserId.ToUserPeer(),
                    updates,
                    excludeAuthKeyId: recipientUserId == input.UserId ? input.PermAuthKeyId : 0);
            }
        }
        else
        {
            var exceptionId = $"exception-{input.UserId}-{targetUserId}";
            var exceptionDoc = new BsonDocument
            {
                ["_id"] = exceptionId,
                ["OwnerUserId"] = input.UserId,
                ["TargetUserId"] = targetUserId,
                ["CreatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            };
            await exceptionsCol.ReplaceOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", exceptionId),
                exceptionDoc,
                new ReplaceOptions { IsUpsert = true });

            logger.LogInformation("Added private paid messages exception: {ExceptionId}", exceptionId);

            // Private chat fee exemption changed: update peerSettings.charge_paid_message_stars immediately.
            await peerSettingsService.PushUpdateAsync(
                input.UserId,
                new Peer(PeerType.User, targetUserId),
                layer: input.Layer);
        }

        return new TBoolTrue();
    }

    private async Task RefundChargedMessagesAsync(
        IRequestInput input,
        long targetUserId,
        IChannelReadModel? monoforum,
        long? parentPeerId)
    {
        var revenueCol = database.GetCollection<BsonDocument>("paid_messages_revenue");
        var revenueFilter = parentPeerId.HasValue
            ? Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("ParentPeerId", parentPeerId.Value),
                Builders<BsonDocument>.Filter.Eq("SenderUserId", targetUserId),
                Builders<BsonDocument>.Filter.Eq("Refunded", false))
            : Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("ReceiverUserId", input.UserId),
                Builders<BsonDocument>.Filter.Eq("SenderUserId", targetUserId),
                Builders<BsonDocument>.Filter.Eq("Refunded", false),
                Builders<BsonDocument>.Filter.Or(
                    Builders<BsonDocument>.Filter.Eq("ParentPeerId", BsonNull.Value),
                    Builders<BsonDocument>.Filter.Exists("ParentPeerId", false)));

        var revenueRecords = await revenueCol.Find(revenueFilter).ToListAsync();
        if (revenueRecords.Count == 0)
        {
            return;
        }

        var refundAmount = revenueRecords.Sum(r => StarsBalanceHelper.ReadBsonLong(r, "StarsAmount"));
        if (refundAmount <= 0)
        {
            return;
        }

        var paidMessageCount = (int)Math.Min(int.MaxValue,
            revenueRecords.Sum(r => Math.Max(1L, StarsBalanceHelper.ReadBsonLong(r, "MessageCount"))));
        var recordIds = revenueRecords.Select(r => r["_id"]).ToList();
        var txId = StarsBalanceHelper.NewTransactionId();

        if (parentPeerId.HasValue && monoforum != null)
        {
            var revenueChannelId = monoforum.LinkedMonoforumId ?? parentPeerId.Value;

            // Debit channel Stars revenue before crediting sender.
            await ChannelRevenueHelper.DebitAsync(
                database,
                revenueChannelId,
                ChannelRevenueHelper.StarsCurrency,
                refundAmount,
                targetUserId: targetUserId,
                refund: true,
                title: "Paid message refund");

            await StarsBalanceHelper.AddBalanceAsync(database, targetUserId, refundAmount);
            await StarsBalanceHelper.AddTransactionAsync(
                database,
                targetUserId,
                refundAmount,
                peerChannelId: revenueChannelId,
                title: "Paid message refund",
                refund: true,
                paidMessages: paidMessageCount,
                transactionId: txId);

            await revenueCol.UpdateManyAsync(
                Builders<BsonDocument>.Filter.In("_id", recordIds),
                Builders<BsonDocument>.Update.Set("Refunded", true));

            await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, database, targetUserId);
            await BalancePushHelper.PushChannelRevenueStatusByLookupAsync(
                objectMessageSender, database, revenueChannelId, ChannelRevenueHelper.StarsCurrency);
        }
        else
        {
            // Atomically debit receiver's real Stars wallet before crediting sender.
            await StarsBalanceHelper.DebitOrThrowAsync(database, input.UserId, refundAmount);
            await StarsBalanceHelper.AddBalanceAsync(database, targetUserId, refundAmount);

            await StarsBalanceHelper.AddTransactionAsync(
                database,
                input.UserId,
                -refundAmount,
                peerUserId: targetUserId,
                refund: true,
                paidMessages: paidMessageCount,
                transactionId: txId);
            await StarsBalanceHelper.AddTransactionAsync(
                database,
                targetUserId,
                refundAmount,
                peerUserId: input.UserId,
                refund: true,
                paidMessages: paidMessageCount,
                transactionId: txId);

            await revenueCol.UpdateManyAsync(
                Builders<BsonDocument>.Filter.In("_id", recordIds),
                Builders<BsonDocument>.Update.Set("Refunded", true));

            await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, database, input.UserId);
            await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, database, targetUserId);
        }

        logger.LogInformation("Refunded {Amount} stars for {Count} paid messages to sender {SenderId} (parentPeer={ParentPeerId})",
            refundAmount, revenueRecords.Count, targetUserId, parentPeerId);

        // Emit service message through EventFlow message pipeline.
        var refundAction = new TMessageActionPaidMessagesRefunded
        {
            Count = revenueRecords.Count,
            Stars = refundAmount
        };

        var destinationPeer = parentPeerId.HasValue
            ? new Peer(PeerType.Channel, parentPeerId.Value)
            : new Peer(PeerType.User, targetUserId);

        var sendInput = new SendMessageInput(
            input.ToRequestInfo() with { ReqMsgId = 0 },
            input.UserId,
            destinationPeer,
            string.Empty,
            Random.Shared.NextInt64(),
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: refundAction,
            savedPeerId: parentPeerId.HasValue ? new Peer(PeerType.User, targetUserId) : null
        );

        await messageAppService.SendMessageAsync([sendInput]);
    }
}
