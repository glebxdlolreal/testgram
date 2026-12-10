using MongoDB.Driver;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.Phone;
using MyTelegram.Schema;
using MyTelegram.Schema.Phone;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Phone;

internal sealed class SendGroupCallMessageHandler(
    IMongoDatabase mongoDatabase,
    IAccessHashHelper2 accessHashHelper2,
    IIdGenerator idGenerator,
    IPeerHelper peerHelper,
    IObjectMessageSender objectMessageSender,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IUserConverterService? userConverterService = null,
    IChatConverterService? chatConverterService = null,
    IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<RequestSendGroupCallMessage, IUpdates>
{
    private readonly IMongoCollection<GroupCallDocument> _groupCallCollection =
        mongoDatabase.GetCollection<GroupCallDocument>("group_calls");
    private readonly IMongoCollection<GroupCallDonorDocument> _donorCollection =
        mongoDatabase.GetCollection<GroupCallDonorDocument>("group_call_donors");
    private readonly IMongoCollection<GroupCallStoredMessageDocument> _messagesCollection =
        mongoDatabase.GetCollection<GroupCallStoredMessageDocument>("group_call_messages");

    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestSendGroupCallMessage obj)
    {
        var filter = GroupCallStateHelper.Filter(obj.Call, input, accessHashHelper2);
        var groupCall = await _groupCallCollection.Find(filter).FirstOrDefaultAsync();
        if (groupCall == null || !groupCall.Active || !groupCall.MessagesEnabled)
        {
            RpcErrors.RpcErrors400.GroupcallInvalid.ThrowRpcError();
            return null!;
        }

        var fromPeer = obj.SendAs != null
            ? GroupCallStateHelper.NormalizeSelf(peerHelper.GetPeer(obj.SendAs, input.UserId))
            : new Peer(PeerType.User, input.UserId);
        if (fromPeer == null)
        {
            RpcErrors.RpcErrors400.SendAsPeerInvalid.ThrowRpcError();
            return null!;
        }

        // Verify the caller is allowed to send messages as the requested peer.
        await GroupCallStateHelper.EnsureAuthorizedPeerIdentityAsync(
            fromPeer,
            input.UserId,
            channelAdminRightsChecker,
            RpcErrors.RpcErrors400.SendAsPeerInvalid);

        var maxMessageLength = appConfigHelper?.GetInt32Value("group_call_message_length_limit", 128) ?? 128;
        if (obj.AllowPaidStars is > 0 && maxMessageLength < 400)
        {
            // Paid tiers in stars_groupcall_message_limits allow up to 400 chars.
            maxMessageLength = 400;
        }
        if (obj.Message?.Text != null && obj.Message.Text.Length > maxMessageLength)
        {
            RpcErrors.RpcErrors400.MessageTooLong.ThrowRpcError();
        }

        // The message is styled text, so its entities are checked and legally nested before being
        // stored and echoed to every participant. See https://corefork.telegram.org/api/entities
        MessageEntityValidator.Validate(obj.Message!.Text, obj.Message.Entities);
        obj.Message.Entities = new TVector<IMessageEntity>(
            MessageEntityNormalizer.Normalize(obj.Message.Text, obj.Message.Entities));

        var existing = groupCall.Messages.FirstOrDefault(message =>
            message.RandomId == obj.RandomId &&
            message.FromPeerId == fromPeer.PeerId &&
            message.FromPeerType == (int)fromPeer.PeerType);
        if (existing != null && !existing.Deleted)
        {
            return GroupCallStateHelper.Updates(GroupCallStateHelper.CreateMessageUpdate(
                groupCall,
                ToGroupCallMessage(existing, obj.Message)));
        }

        var canManage = await GroupCallStateHelper.CanManageCallAsync(groupCall, input.UserId, channelAdminRightsChecker);
        var requiredStars = groupCall.SendPaidMessagesStars.GetValueOrDefault(0);
        var allowPaidStars = obj.AllowPaidStars.GetValueOrDefault(0);

        var maxPaidStars = appConfigHelper?.GetInt64Value("stars_groupcall_message_amount_max", 35000) ?? 35000;
        if (allowPaidStars < 0 || allowPaidStars > maxPaidStars)
        {
            RpcErrors.RpcErrors400.StarsAmountInvalid.ThrowRpcError();
            return null!;
        }

        if (requiredStars > 0 && !canManage && allowPaidStars < requiredStars)
        {
            RpcErrors.RpcErrors403.AllowPaymentRequiredX.ThrowRpcError(requiredStars);
            return null!;
        }

        var chargedStars = allowPaidStars > 0 ? allowPaidStars : 0L;
        var messageId = (int)await idGenerator.NextIdAsync(IdType.MessageId, input.UserId);
        var currentDate = GroupCallStateHelper.CurrentDate();

        if (chargedStars > 0)
        {
            // Atomically debit the payer before crediting the counterparty or recording the donation.
            await StarsBalanceHelper.DebitOrThrowAsync(mongoDatabase, input.UserId, chargedStars);

            var peerChannelId = (PeerType)groupCall.PeerType == PeerType.Channel ? groupCall.PeerId : (long?)null;
            var peerUserId = peerChannelId == null ? groupCall.CreatorId : (long?)null;
            var txId = await StarsBalanceHelper.AddTransactionAsync(
                mongoDatabase,
                input.UserId,
                -chargedStars,
                peerUserId: peerUserId,
                peerChannelId: peerChannelId,
                title: groupCall.Title,
                phonegroupMessage: true,
                paidMessages: 1,
                msgId: messageId);

            if ((PeerType)groupCall.PeerType == PeerType.Channel)
            {
                await ChannelRevenueHelper.CreditAsync(
                    mongoDatabase,
                    groupCall.PeerId,
                    ChannelRevenueHelper.StarsCurrency,
                    chargedStars,
                    sourceUserId: input.UserId,
                    title: groupCall.Title,
                    msgId: messageId,
                    paidMessages: 1,
                    transactionId: txId);
                await BalancePushHelper.PushChannelRevenueStatusByLookupAsync(
                    objectMessageSender,
                    mongoDatabase,
                    groupCall.PeerId,
                    ChannelRevenueHelper.StarsCurrency);
            }
            else if (groupCall.CreatorId > 0 && groupCall.CreatorId != input.UserId)
            {
                await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, groupCall.CreatorId, chargedStars);
                await StarsBalanceHelper.AddTransactionAsync(
                    mongoDatabase,
                    groupCall.CreatorId,
                    chargedStars,
                    peerUserId: input.UserId,
                    title: groupCall.Title,
                    phonegroupMessage: true,
                    paidMessages: 1,
                    msgId: messageId,
                    transactionId: txId);
                await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, groupCall.CreatorId);
            }

            await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, input.UserId);

            // Atomically accumulate donor total for phone.getGroupCallStars.
            var donorId = $"{groupCall.CallId}:{(int)fromPeer.PeerType}:{fromPeer.PeerId}";
            var donorUpdate = Builders<GroupCallDonorDocument>.Update
                .SetOnInsert(d => d.Id, donorId)
                .SetOnInsert(d => d.CallId, groupCall.CallId)
                .SetOnInsert(d => d.UserId, input.UserId)
                .SetOnInsert(d => d.PeerId, fromPeer.PeerId)
                .SetOnInsert(d => d.PeerType, (int)fromPeer.PeerType)
                .SetOnInsert(d => d.Anonymous, false)
                .Set(d => d.LastDate, currentDate)
                .Inc(d => d.Stars, chargedStars);
            await _donorCollection.UpdateOneAsync(
                d => d.Id == donorId,
                donorUpdate,
                new UpdateOptions { IsUpsert = true });
        }

        var paidStars = chargedStars > 0 ? chargedStars : (long?)null;
        var groupCallMessage = new TGroupCallMessage
        {
            Id = messageId,
            FromId = GroupCallStateHelper.ToPeer(fromPeer.PeerType, fromPeer.PeerId),
            Date = currentDate,
            Message = obj.Message,
            PaidMessageStars = paidStars,
            FromAdmin = canManage
        };

        groupCall.Messages.Add(new GroupCallMessageDoc
        {
            Id = messageId,
            RandomId = obj.RandomId,
            FromPeerId = fromPeer.PeerId,
            FromPeerType = (int)fromPeer.PeerType,
            Date = currentDate,
            Text = obj.Message.Text,
            MessageBytes = obj.Message.ToBytes(),
            PaidMessageStars = paidStars,
            FromAdmin = canManage
        });
        groupCall.Version++;
        await _groupCallCollection.ReplaceOneAsync(filter, groupCall);

        await _messagesCollection.ReplaceOneAsync(
            m => m.Id == $"{groupCall.CallId}:{messageId}",
            new GroupCallStoredMessageDocument
            {
                Id = $"{groupCall.CallId}:{messageId}",
                CallId = groupCall.CallId,
                MessageId = messageId,
                RandomId = obj.RandomId,
                SenderUserId = input.UserId,
                FromPeerId = fromPeer.PeerId,
                FromPeerType = (int)fromPeer.PeerType,
                Date = currentDate,
                Text = obj.Message.Text,
                MessageBytes = obj.Message.ToBytes(),
                PaidMessageStars = paidStars,
                FromAdmin = canManage,
                Deleted = false
            },
            new ReplaceOptions { IsUpsert = true });

        var updateList = new List<IUpdate>
        {
            GroupCallStateHelper.CreateMessageUpdate(groupCall, groupCallMessage)
        };
        if (chargedStars > 0)
        {
            updateList.Add(GroupCallStateHelper.CreateCallUpdate(groupCall, input.UserId, peerHelper));
        }

        var updates = GroupCallStateHelper.Updates(updateList.ToArray());
        if (userConverterService != null && chatConverterService != null)
        {
            var userIds = fromPeer.PeerType == PeerType.User ? new[] { fromPeer.PeerId } : Array.Empty<long>();
            var channelIds = fromPeer.PeerType == PeerType.Channel ? new[] { fromPeer.PeerId } : Array.Empty<long>();
            (updates.Users, updates.Chats) = await GroupCallStateHelper.LoadUsersAndChatsAsync(
                input, userConverterService, chatConverterService, userIds, channelIds);
        }

        await GroupCallStateHelper.PushUpdatesToCallSubscribersAsync(
            objectMessageSender,
            groupCall,
            updates,
            input.UserId);

        return updates;
    }

    private static TGroupCallMessage ToGroupCallMessage(GroupCallMessageDoc doc, ITextWithEntities fallbackMessage)
    {
        return new TGroupCallMessage
        {
            Id = doc.Id,
            FromId = GroupCallStateHelper.ToPeer((PeerType)doc.FromPeerType, doc.FromPeerId),
            Date = doc.Date,
            Message = fallbackMessage,
            PaidMessageStars = doc.PaidMessageStars,
            FromAdmin = doc.FromAdmin
        };
    }
}
