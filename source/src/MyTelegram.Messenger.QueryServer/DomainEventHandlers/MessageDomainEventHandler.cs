using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Communities;
using MyTelegram.Messenger.Services.Interfaces;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.PaidMedia;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.WebPages;
namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

public partial class MessageDomainEventHandler(
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IAckCacheService ackCacheService,
    IChatEventCacheHelper chatEventCacheHelper,
    ILogger<MessageDomainEventHandler> logger,
    IQueryProcessor queryProcessor,
    IUpdatesConverterService updatesConverterService,
    IMessageConverterService messageConverterService,
    MyTelegram.Messenger.Services.Business.IBusinessBotNotifier businessBotNotifier,
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService,
    IChannelAppService channelAppService,
    ISendMessageConverterService sendMessageConverterService,
    IEditMessageConverterService editMessageConverterService,
    IInviteToChannelConverterService inviteToChannelConverterService,
    IJoinChannelConverterService joinChannelConverterService,
    IPhotoAppService photoAppService,
    MessagePushDataBuilder pushDataBuilder,
    IMongoDatabase mongoDatabase,
    MyTelegram.Messenger.Services.Bots.IBotGroupPrivacyFilter botGroupPrivacyFilter,
    MyTelegram.Messenger.Services.Bots.IGuestChatDispatcher guestChats)
    : DomainEventHandlerBase(objectMessageSender,
            commandBus,
            idGenerator,
            ackCacheService),
        ISubscribeSynchronousTo<EditMessageSaga, EditMessageSagaId, OutboxMessageEditCompletedSagaEvent>,
        ISubscribeSynchronousTo<EditMessageSaga, EditMessageSagaId, InboxMessageEditCompletedSagaEvent>,
        ISubscribeSynchronousTo<MessageAggregate, MessageId, ChannelMessagePinnedEvent>,
        ISubscribeSynchronousTo<MessageAggregate, MessageId, MessageReplyUpdatedEvent>,
        ISubscribeSynchronousTo<SendMessageSaga, SendMessageSagaId, SendOutboxMessageCompletedSagaEvent>,
        ISubscribeSynchronousTo<SendMessageSaga, SendMessageSagaId, ReceiveInboxMessageCompletedSagaEvent>
{
    public Task HandleAsync(
        IDomainEvent<EditMessageSaga, EditMessageSagaId, InboxMessageEditCompletedSagaEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var toPeer = domainEvent.AggregateEvent.NewMessageItem.OwnerPeer;
        var updates = editMessageConverterService.ToEditMessageUpdates(domainEvent.AggregateEvent);
        return PushUpdatesToPeerAsync(toPeer,
            updates,
            pts: domainEvent.AggregateEvent.NewMessageItem.Pts,
            updatesType: UpdatesType.Updates
        );
    }

    public async Task HandleAsync(
        IDomainEvent<EditMessageSaga, EditMessageSagaId, OutboxMessageEditCompletedSagaEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        if (domainEvent.AggregateEvent.NewMessageItem.QuickReplyItem != null)
        {
            await HandleEditQuickReplyMessageAsync(domainEvent.AggregateEvent);
            return;
        }

        var requestInfo = domainEvent.AggregateEvent.RequestInfo;
        var editedItem = domainEvent.AggregateEvent.NewMessageItem;
        var updates = editMessageConverterService.ToEditMessageUpdates(requestInfo.UserId, domainEvent.AggregateEvent);

        var businessResult = await businessBotNotifier.BuildSentResultAsync(requestInfo,
            [editedItem]);
        if (businessResult != null)
        {
            await SendRpcMessageToClientAsync(requestInfo, businessResult);
        }
        else
        {
            await SendRpcMessageToClientAsync(requestInfo,
                updates,
                requestInfo.UserId,
                editedItem.Pts,
                editedItem.ToPeer.PeerType
            );
        }

        // Channel message shares the same message, edit out message should notify channel member
        if (editedItem.ToPeer.PeerType == PeerType.Channel)
        {
            if (editedItem.Media is TMessageMediaPaidMedia)
            {
                var channelReadModel = await channelAppService.GetAsync(editedItem.ToPeer.PeerId);
                var privilegedUsers = new HashSet<long>();
                if (channelReadModel != null)
                {
                    if (channelReadModel.CreatorId > 0)
                    {
                        privilegedUsers.Add(channelReadModel.CreatorId);
                    }

                    foreach (var admin in channelReadModel.AdminList)
                    {
                        privilegedUsers.Add(admin.UserId);
                    }
                }

                var paidDoc = PaidMediaHelper.ResolveForMessageItem(mongoDatabase, editedItem);
                if (paidDoc != null)
                {
                    if (paidDoc.SenderUserId > 0)
                    {
                        privilegedUsers.Add(paidDoc.SenderUserId);
                    }

                    foreach (var buyerId in paidDoc.BuyerUserIds)
                    {
                        privilegedUsers.Add(buyerId);
                    }
                }

                foreach (var privilegedUserId in privilegedUsers)
                {
                    var revealedUpdates = editMessageConverterService.ToEditMessageUpdates(privilegedUserId, domainEvent.AggregateEvent);
                    var excludeAuthKey = privilegedUserId == requestInfo.UserId
                        ? requestInfo.PermAuthKeyId
                        : (long?)null;
                    await PushUpdatesToPeerAsync(
                        privilegedUserId.ToUserPeer(),
                        revealedUpdates,
                        excludeAuthKeyId: excludeAuthKey,
                        pts: 0,
                        updatesType: UpdatesType.Updates,
                        skipSaveUpdates: true);
                }

                var channelEditUpdates = editMessageConverterService.ToEditMessageUpdates(-1, domainEvent.AggregateEvent);
                await PushMessageToPeerAsync(
                    editedItem.ToPeer,
                    channelEditUpdates,
                    excludeUserId: requestInfo.UserId,
                    pts: editedItem.Pts,
                    excludeUserIds: privilegedUsers.ToList());
            }
            else
            {
                var editChannelReadModel = await channelAppService.GetAsync((long?)editedItem.ToPeer.PeerId);
                if (editChannelReadModel?.IsMonoforum == true)
                {
                    var topicUserId = editedItem.SavedPeerId?.PeerType == PeerType.User
                        ? editedItem.SavedPeerId.PeerId
                        : (long?)null;
                    var audience = await MonoforumAccessHelper.GetTopicAudienceUserIdsAsync(
                        editChannelReadModel, topicUserId, channelAppService);
                    foreach (var recipientUserId in audience)
                    {
                        var recipientEditUpdates = editMessageConverterService.ToEditMessageUpdates(
                            recipientUserId, domainEvent.AggregateEvent);
                        var excludeAuthKey = recipientUserId == requestInfo.UserId
                            ? requestInfo.PermAuthKeyId
                            : (long?)null;
                        await PushUpdatesToPeerAsync(
                            recipientUserId.ToUserPeer(),
                            recipientEditUpdates,
                            excludeAuthKeyId: excludeAuthKey,
                            pts: 0,
                            updatesType: UpdatesType.Updates,
                            skipSaveUpdates: true);
                    }
                }
                else
                {
                    var selfOtherDeviceUpdates = editMessageConverterService.ToEditMessageUpdates(requestInfo.UserId, domainEvent.AggregateEvent);
                    await PushUpdatesToPeerAsync(
                        requestInfo.UserId.ToUserPeer(),
                        selfOtherDeviceUpdates,
                        excludeAuthKeyId: requestInfo.PermAuthKeyId,
                        pts: 0,
                        updatesType: UpdatesType.Updates,
                        skipSaveUpdates: true);

                    var channelEditUpdates = editMessageConverterService.ToEditMessageUpdates(-1, domainEvent.AggregateEvent);
                    var editGlobalSeqNo = await SavePushUpdatesAsync(
                        editedItem.ToPeer.PeerId,
                        channelEditUpdates,
                        editedItem.Pts,
                        excludeAuthKeyId: null,
                        excludeUserId: null);
                    await UpdateSelfGlobalSeqNoAfterSendChannelMessageAsync(requestInfo.UserId, editGlobalSeqNo, requestInfo.PermAuthKeyId);
                    await PushUpdatesToPeerAsync(
                        editedItem.ToPeer,
                        channelEditUpdates,
                        excludeUserId: requestInfo.UserId,
                        pts: editedItem.Pts,
                        skipSaveUpdates: true);
                }
            }
        }
        else
        {
            var ownerUserId = editedItem.OwnerPeer.PeerId;
            var selfOtherDeviceUpdates = editMessageConverterService.ToEditMessageUpdates(ownerUserId, domainEvent.AggregateEvent);
            await PushUpdatesToPeerAsync(
                editedItem.OwnerPeer,
                selfOtherDeviceUpdates,
                excludeAuthKeyId: ownerUserId == requestInfo.UserId ? requestInfo.PermAuthKeyId : null,
                pts: editedItem.Pts,
                updatesType: UpdatesType.Updates);
        }
    }

    public Task HandleAsync(IDomainEvent<MessageAggregate, MessageId, ChannelMessagePinnedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public async Task HandleAsync(IDomainEvent<MessageAggregate, MessageId, MessageReplyUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var messageReadModel = await queryProcessor.ProcessAsync(new GetMessageByIdQuery(MessageId
                .Create(domainEvent.AggregateEvent.OwnerChannelId, domainEvent.AggregateEvent.MessageId).Value),
            cancellationToken);

        if (messageReadModel != null)
        {
            //var message = messageLayeredService.Converter.ToMessage(messageReadModel, null, null, 0);

            // Rendered with selfUserId = 0 because this update is broadcast to all channel subscribers;
            // passing SenderUserId would leak revealed paid media and out=true to non-buyers.
            var message = messageConverterService.ToMessage(0, messageReadModel);
            if (message is TMessage tMessage)
            {
                tMessage.EditDate = DateTime.UtcNow.ToTimestamp();
                tMessage.EditHide = true;
            }

            var update = new TUpdateEditChannelMessage
            {
                Message = message,
                Pts = domainEvent.AggregateEvent.Pts,
                PtsCount = 1
            };
            var chats = new TVector<IChat>();
            try
            {
                chats.Add(await chatConverterService.GetChannelAsync(
                    RequestInfo.Empty, domainEvent.AggregateEvent.OwnerChannelId, false, false));
            }
            catch
            {
            }

            var updates = new TUpdates
            {
                Updates = new TVector<IUpdate>(update),
                Users = [],
                Chats = chats,
                Date = DateTime.UtcNow.ToTimestamp()
            };

            await PushUpdatesToPeerAsync(
                domainEvent.AggregateEvent.OwnerChannelId.ToChannelPeer(),
                updates,
                pts: domainEvent.AggregateEvent.Pts);
        }
    }

    private Task<TUser> GetUserAsync(IRequestWithAccessHashKeyId request, long userId/*, long selfUserId*/)
    {
        return userConverterService.GetUserAsync(request, userId);
    }

    private async Task HandleCreateChannelAsync(SendOutboxMessageCompletedSagaEvent aggregateEvent)
    {
        var item = aggregateEvent.MessageItem;
        if (chatEventCacheHelper.TryRemoveChannelCreatedEvent(item.ToPeer.PeerId,
                out var eventData))
        {
            var channelId = eventData.ChannelId;
            //var updates = updatesLayeredService.GetConverter(aggregateEvent.RequestInfo.Layer)
            //    .ToCreateChannelUpdates(eventData, aggregateEvent);
            var updates = await updatesConverterService.ToCreateChannelUpdatesAsync(eventData, aggregateEvent, true);
            var updatesForSelfOtherDevices = await updatesConverterService.ToCreateChannelUpdatesAsync(eventData, aggregateEvent, true);
            IObject rpcData = updates;

            if (item.MessageSubType == MessageSubType.AutoCreateChannelFromChat)
            {
                var invitedUsers = new TInvitedUsers
                {
                    Updates = updates,
                    // Users messages.createChat had to skip for privacy reasons.
                    MissingInvitees = [.. eventData.MissingInviteeUserIds.Select(userId => new TMissingInvitee { UserId = userId })]
                };

                rpcData = invitedUsers;
            }

            await SendRpcMessageToClientAsync(aggregateEvent.RequestInfo,
                rpcData,
                item.SenderPeer.PeerId
            );

            await PushUpdatesToChannelSingleMemberAsync(channelId, item.SenderPeer,
                updatesForSelfOtherDevices,
                aggregateEvent.RequestInfo.AuthKeyId,
                pts: item.Pts
            );
        }
        else
        {
            logger.LogWarning("Cannot find cached channel info, channelId: {ChannelId}",
                item.ToPeer.PeerId);
        }
    }

    /// <summary>
    /// A message sent into a <a href="https://corefork.telegram.org/api/business#quick-reply-shortcuts">quick
    /// reply shortcut</a>. tdlib accepts the answer only as <c>updates</c> holding an <c>updateMessageID</c>
    /// per random_id, the stored messages as <c>updateQuickReplyMessage</c>, and exactly one
    /// <c>updateNewQuickReply</c> when the shortcut was created by this send.
    /// </summary>
    private async Task HandleSendQuickReplyMessageAsync(SendOutboxMessageCompletedSagaEvent aggregateEvent)
    {
        var items = aggregateEvent.MessageItems.Where(p => p.QuickReplyItem != null).ToList();
        var requestInfo = aggregateEvent.RequestInfo;
        var selfUserId = requestInfo.UserId;
        var date = DateTime.UtcNow.ToTimestamp();

        TUpdates Build(bool withMessageIds)
        {
            var updates = new List<IUpdate>();
            if (withMessageIds)
            {
                updates.AddRange(items.Select(p => (IUpdate)new TUpdateMessageID
                {
                    Id = p.MessageId,
                    RandomId = p.RandomId
                }));
            }

            var created = items.FirstOrDefault(p => p.QuickReplyItem!.ShouldCreateNewQuickReply);
            if (created != null)
            {
                updates.Add(new TUpdateNewQuickReply
                {
                    QuickReply = new TQuickReply
                    {
                        ShortcutId = created.QuickReplyItem!.ShortcutId,
                        Shortcut = created.QuickReplyItem.Title,
                        TopMessage = items.Min(p => p.MessageId),
                        Count = items.Count
                    }
                });
            }

            updates.AddRange(items.Select(p => (IUpdate)new TUpdateQuickReplyMessage
            {
                Message = messageConverterService.ToMessage(selfUserId, p)
            }));

            return new TUpdates
            {
                Updates = new TVector<IUpdate>(updates),
                Users = [],
                Chats = [],
                Date = date,
                Seq = 0
            };
        }

        if (requestInfo.ReqMsgId != 0)
        {
            await SendRpcMessageToClientAsync(requestInfo, Build(true));
        }

        // Other sessions only reload what changed; tdlib re-fetches shortcuts on start anyway, so these
        // are not stored for getDifference.
        await PushUpdatesToPeerAsync(selfUserId.ToUserPeer(), Build(false), requestInfo.PermAuthKeyId,
            skipSaveUpdates: true);
    }

    private async Task HandleEditQuickReplyMessageAsync(OutboxMessageEditCompletedSagaEvent aggregateEvent)
    {
        var updates = editMessageConverterService.ToEditQuickReplyMessageUpdates(aggregateEvent);
        var updatesForSelfOtherDevices = editMessageConverterService.ToEditQuickReplyMessageUpdates(aggregateEvent);
        await SendRpcMessageToClientAsync(aggregateEvent.RequestInfo, updates);
        await PushUpdatesToPeerAsync(aggregateEvent.RequestInfo.UserId.ToUserPeer(), updatesForSelfOtherDevices,
            aggregateEvent.RequestInfo.PermAuthKeyId);
    }
    private async Task HandleForwardMessageAsync(ReceiveInboxMessageCompletedSagaEvent aggregateEvent)
    {
        var item = aggregateEvent.MessageItem;
        await AnchorForwardedPaidMediaAsync(aggregateEvent.MessageItems);

        var updates = updatesConverterService.ToInboxForwardMessageUpdates(aggregateEvent);
        if (updates is TUpdates tUpdates)
        {
            var fromIds = aggregateEvent.MessageItems
                .Select(p => p.FwdHeader?.FromId)
                .OfType<Peer>()
                .Distinct();
            foreach (var fromId in fromIds)
            {
                switch (fromId.PeerType)
                {
                    case PeerType.Channel:
                        if (tUpdates.Chats.All(c => c.Id != fromId.PeerId))
                        {
                            var channel = await chatConverterService.GetChannelAsync(RequestInfo.Empty, fromId.PeerId, true, null);
                            tUpdates.Chats.Add(channel);
                        }
                        break;
                    case PeerType.User:
                        if (tUpdates.Users.All(u => u.Id != fromId.PeerId))
                        {
                            var user = await userConverterService.GetUserAsync(RequestInfo.Empty, fromId.PeerId, false, false);
                            tUpdates.Users.Add(user);
                        }
                        break;
                }
            }
        }
        await PushUpdatesToPeerAsync(item.OwnerPeer,
            updates,
            pts: item.Pts);
    }

    private async Task HandleInviteToChannelAsync(SendOutboxMessageCompletedSagaEvent aggregateEvent)
    {
        var item = aggregateEvent.MessageItem;
        var invitedUsers = inviteToChannelConverterService.ToInvitedUsers(aggregateEvent);
        var invitedUserIds = new List<long>();
        if (item.MessageAction is TMessageActionChatAddUser messageActionChatAddUser)
        {
            invitedUserIds = messageActionChatAddUser.Users.ToList();
            invitedUserIds.Add(item.SenderUserId);
        }

        // Invitees the invite saga had to drop for privacy reasons are reported alongside the
        // successful ones instead of failing the whole request.
        if (invitedUsers is TInvitedUsers tInvitedUsers &&
            chatEventCacheHelper.TryRemoveMissingInvitees(aggregateEvent.RequestInfo.RequestId, out var missingInviteeUserIds))
        {
            tInvitedUsers.MissingInvitees = [.. missingInviteeUserIds.Select(userId => new TMissingInvitee { UserId = userId })];
        }

        await UpdateChannelAndUserAsync(aggregateEvent.RequestInfo, invitedUsers.Updates, item.ToPeer.PeerId, invitedUserIds);
        await SendRpcMessageToClientAsync(aggregateEvent.RequestInfo,
            invitedUsers,
            item.SenderPeer.PeerId);
        var updatesForSelfOtherDevices = inviteToChannelConverterService.ToInviteToChannelUpdates(aggregateEvent);
        await UpdateChannelAndUserAsync(aggregateEvent.RequestInfo, updatesForSelfOtherDevices, item.ToPeer.PeerId, invitedUserIds);

        await PushUpdatesToPeerAsync(item.SenderPeer, updatesForSelfOtherDevices, excludeAuthKeyId: aggregateEvent.RequestInfo.PermAuthKeyId, skipSaveUpdates: true);


        var updatesForChannelMember = inviteToChannelConverterService.ToInviteToChannelUpdates(aggregateEvent);
        await UpdateChannelAndUserAsync(RequestInfo.Empty with { UserId = -1 }, updatesForChannelMember, item.ToPeer.PeerId, invitedUserIds);

        foreach (var userId in invitedUserIds)
        {
            if (userId == aggregateEvent.RequestInfo.UserId)
            {
                continue;
            }

            await PushUpdatesToChannelSingleMemberAsync(item.ToPeer.PeerId, userId.ToUserPeer(),
                updatesForChannelMember);
        }
        if (item.Post)
        {
            return;
        }
        await PushMessageToPeerAsync(item.ToPeer, updatesForChannelMember, excludeUserId: aggregateEvent.RequestInfo.UserId);
    }

    private async Task HandleReceiveMessageAsync(ReceiveInboxMessageCompletedSagaEvent aggregateEvent)
    {
        await AnchorForwardedPaidMediaAsync(aggregateEvent.MessageItems);
        var updates = sendMessageConverterService.ToUpdates(aggregateEvent);
        var item = aggregateEvent.MessageItems.Last();

        // tdesktop's `Updates::applyUpdatesNoPtsCheck` (api_updates.cpp) routes a
        // `updateShortMessage` / `updateShortChatMessage` push through `DataIsLoaded`
        // which short-circuits to `getDifference()` whenever the sender or chat is
        // not yet cached on the client. The Desktop fork in particular ends up
        // silently dropping the message render until the next manual refresh.
        // Promote inbox short-form updates to a full `TUpdates` with the sender
        // resolved inline so clients can render immediately regardless of cache
        // state.
        updates = await EnrichInboxUpdatesAsync(aggregateEvent, updates);

        // Build a PUSH payload for the recipient(s) so offline devices still get notified.
        // Only personal (user-to-user) messages produce a push here; group/channel pushes are
        // generated in their respective handlers.
        PushData? pushData = null;
        if (item.OwnerPeer.PeerType == PeerType.User && item.ToPeer.PeerType == PeerType.User)
        {
            pushData = await pushDataBuilder.BuildForPersonalMessageAsync(item, aggregateEvent.MessageItems);
        }

        await PushUpdatesToPeerAsync(item.OwnerPeer,
            updates,
            pts: item.Pts,
            senderUserId: item.SenderPeer.PeerId,
            pushData: pushData
        );

        if (item.MessageAction is TMessageActionStarGift or TMessageActionStarGiftUnique && item.RandomId != 0)
        {
            await AnchorGiftAsync(item, inbox: true);
        }

        // Update MessageId in star-gift-offers by RandomId for recipient's message
        if (item.MessageAction is TMessageActionStarGiftPurchaseOffer && item.RandomId != 0)
        {
            var offerCol = mongoDatabase.GetCollection<StarGiftOfferDocument>("star-gift-offers");
            // Update recipient's message id (in case sender's id was already stored)
            var updateResult = await offerCol.UpdateOneAsync(
                Builders<StarGiftOfferDocument>.Filter.Eq(d => d.RandomId, item.RandomId) &
                Builders<StarGiftOfferDocument>.Filter.Eq(d => d.RecipientUserId, item.OwnerPeer.PeerId),
                Builders<StarGiftOfferDocument>.Update.Set(d => d.MessageId, item.MessageId)
            );
        }
    }

    private async Task<IUpdates> EnrichInboxUpdatesAsync(
        ReceiveInboxMessageCompletedSagaEvent aggregateEvent,
        IUpdates updates)
    {
        // Already a full TUpdates (media / forward / service / grouped) -- just make
        // sure the sender's TUser is embedded so tdesktop doesn't trigger a
        // getDifference round-trip when the peer hasn't been cached yet.
        if (updates is TUpdates tUpdates)
        {
            await EnsureSenderUserAsync(aggregateEvent, tUpdates);
            await EnrichGiveawayPeersAsync(aggregateEvent.MessageItems, RequestInfo.Empty, tUpdates);
            return tUpdates;
        }

        // Short-form updates need to be promoted to full TUpdates with the
        // sender resolved so the client can render the message without a
        // round-trip.
        var item = aggregateEvent.MessageItems.Last();
        var senderPeer = item.SenderPeer;
        if (senderPeer.PeerType != PeerType.User && senderPeer.PeerType != PeerType.Self &&
            senderPeer.PeerType != PeerType.Chat)
        {
            return updates;
        }

        var fullUpdates = new TUpdates
        {
            Chats = [],
            Users = [],
            Date = item.Date,
            Seq = 0,
            Updates = new TVector<IUpdate>(aggregateEvent.MessageItems.Select(p => (IUpdate)new TUpdateNewMessage
            {
                Pts = p.Pts,
                PtsCount = 1,
                Message = messageConverterService.ToMessage(p.OwnerPeer.PeerId, p)
            }))
        };

        if (item.MessageActionType == MessageActionType.SetMessagesTtl &&
            item.MessageAction is TMessageActionSetMessagesTTL messageActionSetMessagesTtl)
        {
            fullUpdates.Updates.Insert(0, new TUpdatePeerHistoryTTL
            {
                Peer = item.ToPeer.ToPeer(),
                TtlPeriod = messageActionSetMessagesTtl.Period == 0 ? null : messageActionSetMessagesTtl.Period
            });
        }

        await EnsureSenderUserAsync(aggregateEvent, fullUpdates);
        await EnrichGiveawayPeersAsync(aggregateEvent.MessageItems, RequestInfo.Empty, fullUpdates);
        await EnrichSavedAndForwardedPeersAsync(aggregateEvent.MessageItems, RequestInfo.Empty, fullUpdates);
        return fullUpdates;
    }

    private async Task EnsureSenderUserAsync(
        ReceiveInboxMessageCompletedSagaEvent aggregateEvent,
        TUpdates tUpdates)
    {
        var senderUserId = aggregateEvent.MessageItem.SenderPeer.PeerType switch
        {
            PeerType.User or PeerType.Self => aggregateEvent.MessageItem.SenderPeer.PeerId,
            PeerType.Chat => aggregateEvent.MessageItem.SenderUserId,
            _ => 0L
        };

        if (senderUserId <= 0)
        {
            return;
        }

        if (tUpdates.Users.Any(u => u.Id == senderUserId))
        {
            return;
        }

        try
        {
            // ReceiveInboxMessageCompletedSagaEvent has no RequestInfo (the recipient is
            // not the request initiator), so use RequestInfo.Empty -- GetUserAsync only
            // needs the user id and resolves the rest from read models. Access hash is
            // regenerated client-side by the embedded user object inside the push.
            var user = await userConverterService.GetUserAsync(
                RequestInfo.Empty,
                senderUserId,
                skipSetContactProperties: false,
                skipPrivacy: false);
            tUpdates.Users.Add(user);
        }
        catch (Exception ex)
        {
            // Don't break the inbox push if the sender can't be resolved -- log and fall
            // back to the original short-form push behavior.
            logger.LogWarning(ex,
                "Failed to embed sender {SenderUserId} in inbox updates for owner {OwnerUserId}",
                senderUserId, aggregateEvent.MessageItem.OwnerPeer.PeerId);
        }
    }

    private Task HandleReceiveMessageCompletedAsync(ReceiveInboxMessageCompletedSagaEvent aggregateEvent)
    {
        var item = aggregateEvent.MessageItem;
        return item.MessageSubType switch
        {
            MessageSubType.UpdatePinnedMessage => HandleUpdatePinnedMessageAsync(aggregateEvent),
            MessageSubType.ForwardMessage => HandleForwardMessageAsync(aggregateEvent),
            _ => HandleReceiveMessageAsync(aggregateEvent)
        };
    }

    private async Task HandleSendMessageAsync(SendOutboxMessageCompletedSagaEvent aggregateEvent)
    {
        var item = aggregateEvent.MessageItem;
        foreach (var sent in aggregateEvent.MessageItems)
        {
            try { await guestChats.DispatchAsync(sent); }
            catch (Exception error) { logger.LogError(error, "Guest chat dispatch failed for message {MessageId}", sent.MessageId); }
        }
        if (item.ToPeer.PeerType == PeerType.Channel)
        {
            await HandleSendMessageToChannelAsync(aggregateEvent);
            return;
        }

        await AnchorForwardedPaidMediaAsync(aggregateEvent.MessageItems);

        var selfOtherDeviceUpdates = sendMessageConverterService.ToSelfOtherDeviceUpdates(aggregateEvent);

        await EnrichSavedAndForwardedPeersAsync(aggregateEvent.MessageItems, aggregateEvent.RequestInfo, selfOtherDeviceUpdates);

        var updatesType = UpdatesType.Updates;
        if (item.MessageSubType == MessageSubType.Normal ||
            item.MessageSubType == MessageSubType.ForwardMessage)
        {
            updatesType = UpdatesType.NewMessages;
        }

        // Sent by a connected business bot for its owner: the bot is answered in the business form, the
        // owner's sessions get the ordinary updates below.
        var businessResult = aggregateEvent.RequestInfo.ReqMsgId != 0
            ? await businessBotNotifier.BuildSentResultAsync(aggregateEvent.RequestInfo, aggregateEvent.MessageItems)
            : null;
        if (businessResult != null)
        {
            await SendRpcMessageToClientAsync(aggregateEvent.RequestInfo, businessResult);
            await PushUpdatesToPeerAsync(item.SenderPeer,
                selfOtherDeviceUpdates,
                excludeAuthKeyId: item.SenderPeer.PeerId == aggregateEvent.RequestInfo.UserId
                    ? aggregateEvent.RequestInfo.PermAuthKeyId
                    : null,
                pts: item.Pts,
                updatesType: updatesType
            );
        }
        // when reqMsgId==0 or PhoneCall: push once with full updates (avoid double-push)
        else if (aggregateEvent.RequestInfo.ReqMsgId == 0 || item.MessageSubType == MessageSubType.PhoneCall)
        {
            await PushUpdatesToPeerAsync(item.SenderPeer,
                selfOtherDeviceUpdates,
                pts: item.Pts,
                updatesType: updatesType
            );
        }
        else
        {
            var selfUpdates = sendMessageConverterService.ToUpdates(aggregateEvent);
            await EnrichSavedAndForwardedPeersAsync(aggregateEvent.MessageItems, aggregateEvent.RequestInfo, selfUpdates);
            if (IsGiftAction(item.MessageAction) &&
                await RpcResultShapeDocument.TakeAsync(mongoDatabase, aggregateEvent.RequestInfo.ReqMsgId,
                    aggregateEvent.RequestInfo.UserId) == RpcResultShapeDocument.PaymentResult)
            {
                // The gift message was created by payments.sendStarsForm: clients read it out of the
                // payments.paymentResult answer (tdlib's upgrade/resale promises require exactly this).
                await SendRpcMessageToClientAsync(aggregateEvent.RequestInfo,
                    new MyTelegram.Schema.Payments.TPaymentResult { Updates = selfUpdates },
                    item.SenderPeer.PeerId,
                    item.Pts,
                    item.ToPeer.PeerType);
            }
            else
            {
                await ReplyRpcResultToSenderAsync(aggregateEvent.RequestInfo,
                    item.SenderPeer,
                    selfUpdates,
                    item.SenderPeer.PeerId,
                    item.Pts
                );
            }

            long? excludeAuthKeyId = aggregateEvent.RequestInfo.PermAuthKeyId;
            if (item.MessageActionType == MessageActionType.SetChatTheme && aggregateEvent.RequestInfo.ReqMsgId == 0)
            {
                excludeAuthKeyId = null;
            }

            await PushUpdatesToPeerAsync(item.SenderPeer,
                selfOtherDeviceUpdates,
                excludeAuthKeyId,
                pts: item.Pts,
                updatesType: updatesType
            );
        }

        // Anchor the gift to the sender's copy of its service message (and, for a gift to oneself, to
        // the only copy there is), so later state changes can edit the bubble.
        if (item.MessageAction is TMessageActionStarGift or TMessageActionStarGiftUnique && item.RandomId != 0)
        {
            await AnchorGiftAsync(item, inbox: false);
        }

        // Update MessageId in star-gift-offers by RandomId
        if (item.MessageAction is TMessageActionStarGiftPurchaseOffer && item.RandomId != 0)
        {
            var offerCol = mongoDatabase.GetCollection<StarGiftOfferDocument>("star-gift-offers");
            var updateResult = await offerCol.UpdateOneAsync(
                Builders<StarGiftOfferDocument>.Filter.And(
                    Builders<StarGiftOfferDocument>.Filter.Eq(d => d.RandomId, item.RandomId),
                    Builders<StarGiftOfferDocument>.Filter.Eq(d => d.SenderUserId, item.OwnerPeer.PeerId)
                ),
                Builders<StarGiftOfferDocument>.Update.Set(d => d.SenderMessageId, item.MessageId)
            );
        }
    }

    private void SetChannelInfo(IRequestWithAccessHashKeyId request,
        IUpdates updates,
        IChannelReadModel? channelReadModel,
        IPhotoReadModel? photoReadModel)
    {
        if (channelReadModel == null)
        {
            return;
        }

        if (updates is TUpdates tUpdates)
        {
            if (tUpdates.Chats.All(p => p.Id != channelReadModel.ChannelId))
            {
                var channel =
                    chatConverterService.ToChannel(request, channelReadModel, photoReadModel, null, false);
                tUpdates.Chats.Add(channel);
            }
        }
    }

    private async Task HandleSendMessageToChannelAsync(SendOutboxMessageCompletedSagaEvent aggregateEvent)
    {
        await AnchorForwardedPaidMediaAsync(aggregateEvent.MessageItems);
        var item = aggregateEvent.MessageItem;
        if (item.Media is TMessageMediaGiveaway && item.RandomId != 0)
        {
            await AnchorGiveawayAsync(item);
        }
        var selfUpdates = sendMessageConverterService.ToUpdates(aggregateEvent);
        var selfOtherDeviceUpdates = sendMessageConverterService.ToSelfOtherDeviceUpdates(aggregateEvent);
        //var channelUpdates = updatesConverterService.ToChannelMessageUpdates(aggregateEvent.RequestInfo.UserId, aggregateEvent);
        var channelMemberUpdates = updatesConverterService.ToChannelMessageUpdates(-1, aggregateEvent);
        var channelReadModel = await channelAppService.GetAsync(item.ToPeer.PeerId);
        IChannelReadModel? sendAsReadModel = null;
        IChannelReadModel? forwardFromChannelReadModel = null;

        IPhotoReadModel? sendAsPhotoReadModel = null;
        IPhotoReadModel? forwardFromChannelPhotoReadModel = null;

        if (item.SendAs?.PeerType == PeerType.Channel)
        {
            sendAsReadModel = await channelAppService.GetAsync(item.SendAs.PeerId);
            sendAsPhotoReadModel = await photoAppService.GetAsync(sendAsReadModel?.PhotoId);
        }

        if (item.FwdHeader?.FromId?.PeerType == PeerType.Channel)
        {
            forwardFromChannelReadModel = await channelAppService.GetAsync(item.FwdHeader.FromId.PeerId);
            forwardFromChannelPhotoReadModel = await photoAppService.GetAsync(forwardFromChannelReadModel?.PhotoId);
        }

        var photoReadModel = await photoAppService.GetAsync(channelReadModel.PhotoId);
        IChannelReadModel? linkedBroadcastChannel = null;
        IPhotoReadModel? linkedBroadcastPhoto = null;
        TUser? monoforumTopicUser = null;
        var monoforumTopicUserId = channelReadModel.IsMonoforum && item.SavedPeerId?.PeerType == PeerType.User
            ? item.SavedPeerId.PeerId
            : (long?)null;
        if (channelReadModel.IsMonoforum)
        {
            linkedBroadcastChannel = await MonoforumAccessHelper.GetLinkedBroadcastChannelAsync(
                channelReadModel, channelAppService);
            linkedBroadcastPhoto = linkedBroadcastChannel != null
                ? await photoAppService.GetAsync(linkedBroadcastChannel.PhotoId)
                : null;
            if (monoforumTopicUserId.HasValue)
            {
                monoforumTopicUser = await userConverterService.GetUserAsync(
                    RequestInfo.Empty, monoforumTopicUserId.Value, false, false);
            }
        }

        SetChannelInfo(aggregateEvent.RequestInfo, selfUpdates, channelReadModel, photoReadModel);
        SetChannelInfo(aggregateEvent.RequestInfo, selfUpdates, sendAsReadModel, sendAsPhotoReadModel);
        SetChannelInfo(aggregateEvent.RequestInfo, selfUpdates, linkedBroadcastChannel, linkedBroadcastPhoto);
        SetChannelInfo(aggregateEvent.RequestInfo, selfUpdates, forwardFromChannelReadModel, forwardFromChannelPhotoReadModel);

        SetChannelInfo(aggregateEvent.RequestInfo, selfOtherDeviceUpdates, channelReadModel, photoReadModel);
        SetChannelInfo(aggregateEvent.RequestInfo, selfOtherDeviceUpdates, sendAsReadModel, sendAsPhotoReadModel);
        SetChannelInfo(aggregateEvent.RequestInfo, selfOtherDeviceUpdates, linkedBroadcastChannel, linkedBroadcastPhoto);
        SetChannelInfo(aggregateEvent.RequestInfo, selfOtherDeviceUpdates, forwardFromChannelReadModel, forwardFromChannelPhotoReadModel);

        SetChannelInfo(RequestInfo.Empty with { UserId = -1 }, channelMemberUpdates, channelReadModel, photoReadModel);
        SetChannelInfo(RequestInfo.Empty with { UserId = -1 }, channelMemberUpdates, sendAsReadModel, sendAsPhotoReadModel);
        SetChannelInfo(RequestInfo.Empty with { UserId = -1 }, channelMemberUpdates, linkedBroadcastChannel, linkedBroadcastPhoto);
        SetChannelInfo(RequestInfo.Empty with { UserId = -1 }, channelMemberUpdates, forwardFromChannelReadModel, forwardFromChannelPhotoReadModel);

        // The service update can arrive before getFullChannel or getDialogs.
        // Include the actor and the community title for the first render.
        var change = item.MessageAction as TMessageActionChangeCommunity;
        var community = change?.CommunityId is long communityId
            ? (await CommunityMessagePeers.LoadAsync(mongoDatabase, [communityId])).SingleOrDefault()
            : null;
        var actor = change != null && !item.Post && item.SendAs == null
            ? await userConverterService.GetUserAsync(RequestInfo.Empty, item.SenderUserId, false, false)
            : null;
        void IncludeCommunityChange(IUpdates updates)
        {
            if (change == null || updates is not TUpdates result) return;
            if (actor != null && result.Users.All(u => u.Id != actor.Id)) result.Users.Add(actor);
            if (community != null && result.Chats.All(c => c.Id != community.Id)) result.Chats.Add(community);
            foreach (var channel in result.Chats.OfType<TChannel>().Where(c => c.Id == item.ToPeer.PeerId))
                channel.LinkedCommunityId = change.CommunityId;
        }
        IncludeCommunityChange(selfOtherDeviceUpdates);
        IncludeCommunityChange(channelMemberUpdates);

        await EnrichGiveawayPeersAsync(aggregateEvent.MessageItems, aggregateEvent.RequestInfo, selfUpdates);
        await EnrichGiveawayPeersAsync(aggregateEvent.MessageItems, aggregateEvent.RequestInfo, selfOtherDeviceUpdates);
        await EnrichGiveawayPeersAsync(aggregateEvent.MessageItems, RequestInfo.Empty with { UserId = -1 }, channelMemberUpdates);
        await EnrichSavedAndForwardedPeersAsync(aggregateEvent.MessageItems, aggregateEvent.RequestInfo, selfUpdates);
        await EnrichSavedAndForwardedPeersAsync(aggregateEvent.MessageItems, aggregateEvent.RequestInfo, selfOtherDeviceUpdates);
        await EnrichSavedAndForwardedPeersAsync(aggregateEvent.MessageItems, RequestInfo.Empty with { UserId = -1 }, channelMemberUpdates);

        if (monoforumTopicUser != null)
        {
            if (selfUpdates is TUpdates selfMonoforumUpdates && selfMonoforumUpdates.Users.All(u => u.Id != monoforumTopicUser.Id))
            {
                selfMonoforumUpdates.Users.Add(monoforumTopicUser);
            }

            if (selfOtherDeviceUpdates is TUpdates otherMonoforumUpdates && otherMonoforumUpdates.Users.All(u => u.Id != monoforumTopicUser.Id))
            {
                otherMonoforumUpdates.Users.Add(monoforumTopicUser);
            }

            if (channelMemberUpdates is TUpdates memberMonoforumUpdates && memberMonoforumUpdates.Users.All(u => u.Id != monoforumTopicUser.Id))
            {
                memberMonoforumUpdates.Users.Add(monoforumTopicUser);
            }
        }

        TUser? user = null;
        if (item.FwdHeader?.FromId?.PeerType == PeerType.User)
        {
            var userId = item.FwdHeader.FromId.PeerId;
            user = await userConverterService.GetUserAsync(aggregateEvent.RequestInfo, userId, false, false);

            if (selfUpdates is TUpdates tUpdates)
            {
                tUpdates.Users.Add(user);
            }

            if (selfOtherDeviceUpdates is TUpdates tUpdates2)
            {
                tUpdates2.Users.Add(user);
            }

            if (channelMemberUpdates is TUpdates tUpdates3)
            {
                tUpdates3.Users.Add(user);
            }
        }

        var updatesType = UpdatesType.Updates;
        if (item.MessageSubType == MessageSubType.Normal || item.MessageSubType == MessageSubType.ForwardMessage)
        {
            updatesType = UpdatesType.NewMessages;
        }

        var globalSeqNo = await SavePushUpdatesAsync(item.ToPeer.PeerId,
            channelMemberUpdates,
            item.Pts,
            excludeAuthKeyId: null,
            excludeUserId: null,
            messageId: item.MessageId,
            channelSend: aggregateEvent.MessageItems.Count == 1
                ? ChannelSendConfirmation.ForMessage(aggregateEvent.RequestInfo, item)
                : null
        );
        await UpdateSelfGlobalSeqNoAfterSendChannelMessageAsync(aggregateEvent.RequestInfo.UserId, globalSeqNo, aggregateEvent.RequestInfo.PermAuthKeyId);
        await AddRpcGlobalSeqNoForAuthKeyIdAsync(aggregateEvent.RequestInfo.ReqMsgId, item.SenderPeer.PeerId,
                globalSeqNo)
            ;

        if (aggregateEvent.RequestInfo.ReqMsgId == 0 /*|| item.MessageSubType == MessageSubType.ForwardMessage*/)
        {
            await PushUpdatesToPeerAsync(new Peer(PeerType.User, aggregateEvent.RequestInfo.UserId),
                selfOtherDeviceUpdates,
                pts: 0,
                updatesType: updatesType,
                skipSaveUpdates: true
            );
        }
        else
        {
            await ReplyRpcResultToSenderAsync(aggregateEvent.RequestInfo,
                item.ToPeer,
                selfUpdates,
                aggregateEvent.RequestInfo.UserId,
                item.Pts
            );

            await PushUpdatesToPeerAsync(item.SenderUserId.ToUserPeer(),
                selfOtherDeviceUpdates,
                aggregateEvent.RequestInfo.PermAuthKeyId,
                pts: 0,
                updatesType: updatesType,
                skipSaveUpdates: true
            );
        }

        var channelPush = item.MessageActionType == MessageActionType.None
            ? await pushDataBuilder.BuildForChannelMessageAsync(item, channelReadModel.Title, aggregateEvent.MessageItems)
            : null;
        if (channelPush?.Custom is { } common)
            channelPush = channelPush with { Custom = common with { Mention = false } };

        // Private topic visibility takes precedence over mentions. Resolve only the
        // explicitly named peers and never broadcast a private topic to the channel.
        if (!channelReadModel.IsMonoforum && aggregateEvent.MentionedUserIds?.Count > 0)
        {
            // Channel mentions are high-priority notifications; build a per-mention push so each
            // mentioned user's offline devices ring.
            var mentionedIds = aggregateEvent.MentionedUserIds.Distinct().ToList();
            var members = await queryProcessor.ProcessAsync(new GetChannelMembersByChannelIdQuery(
                item.ToPeer.PeerId, mentionedIds, 0, mentionedIds.Count));
            var mentionPush = channelPush?.Custom is { } custom
                ? channelPush with { Custom = custom with { Mention = true } } : null;

            foreach (var member in members.Where(member => !member.Left && !member.Kicked))
            {
                var mentionedUserId = member.UserId;
                // The sender already receives the RPC result and a separate other-device push.
                if (mentionedUserId == aggregateEvent.RequestInfo.UserId)
                    continue;

                var mentionedUpdates = updatesConverterService.ToChannelMessageUpdates(mentionedUserId, aggregateEvent, true);
                SetChannelInfo(RequestInfo.Empty with { UserId = mentionedUserId }, mentionedUpdates, channelReadModel, photoReadModel);
                SetChannelInfo(RequestInfo.Empty with { UserId = mentionedUserId }, mentionedUpdates, sendAsReadModel, sendAsPhotoReadModel);
                SetChannelInfo(RequestInfo.Empty with { UserId = mentionedUserId }, mentionedUpdates, forwardFromChannelReadModel, forwardFromChannelPhotoReadModel);

                if (user != null)
                {
                    if (mentionedUpdates is TUpdates tUpdates)
                    {
                        tUpdates.Users.Add(user);
                    }
                }

                // Stamp the push with the actual recipient so the dispatcher targets the right devices.
                var targetedPush = member.IsBot || mentionPush is null ? null : mentionPush with { UserId = mentionedUserId };
                await PushUpdatesToPeerAsync(
                    mentionedUserId.ToUserPeer(),
                    mentionedUpdates,
                    skipSaveUpdates: true,
                    pushData: targetedPush);
            }
        }

        if (channelReadModel.IsMonoforum)
        {
            // A monoforum topic is private between the topic owner (SavedPeerId) and the linked
            // broadcast channel's direct-messages admins. Never broadcast to item.ToPeer (which
            // contains every unrelated user who ever messaged the channel).
            var topicAudience = await MonoforumAccessHelper.GetTopicAudienceUserIdsAsync(
                channelReadModel, monoforumTopicUserId, channelAppService);

            foreach (var recipientUserId in topicAudience)
            {
                if (recipientUserId == aggregateEvent.RequestInfo.UserId)
                {
                    continue;
                }

                var recipientUpdates = updatesConverterService.ToChannelMessageUpdates(recipientUserId, aggregateEvent);
                var reqForRecipient = RequestInfo.Empty with { UserId = recipientUserId };
                SetChannelInfo(reqForRecipient, recipientUpdates, channelReadModel, photoReadModel);
                SetChannelInfo(reqForRecipient, recipientUpdates, sendAsReadModel, sendAsPhotoReadModel);
                SetChannelInfo(reqForRecipient, recipientUpdates, linkedBroadcastChannel, linkedBroadcastPhoto);
                SetChannelInfo(reqForRecipient, recipientUpdates, forwardFromChannelReadModel, forwardFromChannelPhotoReadModel);
                if (recipientUpdates is TUpdates recipientTUpdates)
                {
                    if (user != null && recipientTUpdates.Users.All(u => u.Id != user.Id))
                    {
                        recipientTUpdates.Users.Add(user);
                    }

                    if (monoforumTopicUser != null && recipientTUpdates.Users.All(u => u.Id != monoforumTopicUser.Id))
                    {
                        recipientTUpdates.Users.Add(monoforumTopicUser);
                    }
                }

                await PushUpdatesToPeerAsync(
                    recipientUserId.ToUserPeer(),
                    recipientUpdates,
                    pushData: channelPush,
                    updatesType: updatesType,
                    skipSaveUpdates: true);
            }

            return;
        }

        // Bots in group privacy mode do not get messages that are not meant for them.
        var privacyExcludedBotIds = await botGroupPrivacyFilter.GetExcludedBotIdsAsync(channelReadModel, item,
            aggregateEvent.MentionedUserIds);

        var adminUserIds = channelReadModel.AdminList.Select(p => p.UserId).ToList();
        adminUserIds.Insert(0, channelReadModel.CreatorId);
        adminUserIds = adminUserIds.Distinct().ToList();

        // Push per-admin updates directly to each admin's user peer (not item.ToPeer, which would
        // broadcast N duplicate pushes to the entire channel and leak revealed paid media to regular
        // subscribers), then exclude those admins from the channel-wide member push below.
        var pushedAdminIds = new List<long>();
        foreach (var adminUserId in adminUserIds)
        {
            if (adminUserId == aggregateEvent.RequestInfo.UserId)
            {
                continue;
            }

            if (aggregateEvent.MentionedUserIds?.Contains(adminUserId) ?? false)
            {
                continue;
            }

            if (privacyExcludedBotIds.Contains(adminUserId))
            {
                continue;
            }

            var adminUpdates = updatesConverterService.ToChannelMessageUpdates(adminUserId, aggregateEvent);
            SetChannelInfo(RequestInfo.Empty with { UserId = adminUserId }, adminUpdates, channelReadModel, photoReadModel);
            SetChannelInfo(RequestInfo.Empty with { UserId = adminUserId }, adminUpdates, sendAsReadModel, sendAsPhotoReadModel);
            SetChannelInfo(RequestInfo.Empty with { UserId = adminUserId }, adminUpdates, forwardFromChannelReadModel, forwardFromChannelPhotoReadModel);
            if (user != null && adminUpdates is TUpdates adminTUpdates)
            {
                adminTUpdates.Users.Add(user);
            }

            IncludeCommunityChange(adminUpdates);
            await PushUpdatesToPeerAsync(adminUserId.ToUserPeer(),
                adminUpdates,
                pushData: channelPush,
                updatesType: updatesType,
                skipSaveUpdates: true
            );
            pushedAdminIds.Add(adminUserId);
        }

        // Only send member left message to group admins
        if (aggregateEvent.MessageItem.MessageActionType == MessageActionType.ChatDeleteUser)
        {
            return;
        }

        var excludedMemberIds = (aggregateEvent.MentionedUserIds ?? [])
            .Concat(privacyExcludedBotIds)
            .Concat(pushedAdminIds)
            .Distinct()
            .ToList();

        await PushUpdatesToPeerAsync(item.ToPeer,
                channelMemberUpdates,
                excludeUserId:aggregateEvent.RequestInfo.UserId,
                pts: item.Pts,
                updatesType: updatesType,
                skipSaveUpdates: true,
                pushData: channelPush,
                excludeUserIds: excludedMemberIds.Count > 0 ? excludedMemberIds : null
            )
            ;
    }

    private Task HandleSendOutboxMessageCompletedAsync(SendOutboxMessageCompletedSagaEvent aggregateEvent)
    {
        var item = aggregateEvent.MessageItem;
        if (item.QuickReplyItem != null)
        {
            return HandleSendQuickReplyMessageAsync(aggregateEvent);
        }

        return item.MessageSubType switch
        {
            //MessageSubType.CreateChat => HandleCreateChatAsync(aggregateEvent),
            MessageSubType.CreateChannel => HandleCreateChannelAsync(aggregateEvent),
            MessageSubType.AutoCreateChannelFromChat => HandleCreateChannelAsync(aggregateEvent),
            MessageSubType.InviteToChannel => HandleInviteToChannelAsync(aggregateEvent),
            MessageSubType.UpdatePinnedMessage => HandleUpdatePinnedMessageAsync(aggregateEvent),
            MessageSubType.ChatJoinByLink => HandleJoinChannelAsync(aggregateEvent),
            MessageSubType.ChatJoinBySelf => HandleJoinChannelAsync(aggregateEvent),
            MessageSubType.ChatJoinByRequest => HandleJoinChannelAsync(aggregateEvent),
            _ => HandleSendMessageAsync(aggregateEvent)
        };
    }

    private async Task HandleUpdatePinnedMessageAsync(ReceiveInboxMessageCompletedSagaEvent aggregateEvent)
    {
        var updates = updatesConverterService.ToUpdatePinnedMessageUpdates(aggregateEvent);
        var item = aggregateEvent.MessageItem;
        await PushUpdatesToPeerAsync(item.OwnerPeer,
            updates,
            pts: item.Pts);
    }

    private async Task HandleUpdatePinnedMessageAsync(SendOutboxMessageCompletedSagaEvent aggregateEvent)
    {
        var item = aggregateEvent.MessageItem;
        var updates = updatesConverterService.ToUpdatePinnedMessageUpdates(aggregateEvent);

        if (item.ToPeer.PeerType == PeerType.Channel)
        {
            // Never save channel PTS into the sender's user UpdatesReadModel box.
            await PushUpdatesToPeerAsync(item.SenderPeer,
                updates,
                pts: 0,
                skipSaveUpdates: true);

            var channelUpdates = updatesConverterService.ToUpdatePinnedMessageServiceUpdates(0, aggregateEvent);
            if (channelUpdates is TUpdates tUpdates)
            {
                // Use RequestInfo.Empty so the embedded user does not carry Self = true for other channel members.
                var user = await GetUserAsync(RequestInfo.Empty, aggregateEvent.RequestInfo.UserId);
                tUpdates.Users.Add(user);
            }

            await PushUpdatesToPeerAsync(item.ToPeer,
                channelUpdates,
                excludeUserId: aggregateEvent.RequestInfo.UserId,
                pts: item.Pts
            );
            return;
        }

        await PushUpdatesToPeerAsync(item.SenderPeer,
            updates,
            pts: item.Pts);
    }

    public Task HandleAsync(
        IDomainEvent<SendMessageSaga, SendMessageSagaId, ReceiveInboxMessageCompletedSagaEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        return HandleReceiveMessageCompletedAsync(domainEvent.AggregateEvent);
    }

    public Task HandleAsync(
        IDomainEvent<SendMessageSaga, SendMessageSagaId, SendOutboxMessageCompletedSagaEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        return HandleSendOutboxMessageCompletedAsync(domainEvent.AggregateEvent);
    }

    private async Task UpdateChannelAndUserAsync(RequestInfo requestInfo, IUpdates updates, long channelId, List<long>? userIds)
    {
        if (updates is TUpdates tUpdates)
        {
            if (tUpdates.Chats.Count == 0)
            {
                var channel = await chatConverterService.GetChannelAsync(requestInfo, channelId, false, false);
                tUpdates.Chats = [channel];
            }

            if (userIds?.Count > 0)
            {
                var users = await userConverterService.GetUserListAsync(requestInfo, userIds);
                foreach (var layeredUser in users)
                {
                    tUpdates.Users.Add(layeredUser);
                }
            }
        }
    }

    /// <summary>
    /// Links forwarded paid-media copies (including non-channel bot paid media whose forward header
    /// carries no <c>channel_post</c>) back to their canonical <see cref="PaidMediaDocument"/>.
    /// </summary>
    private async Task AnchorForwardedPaidMediaAsync(IReadOnlyCollection<MessageItem> items)
    {
        foreach (var item in items)
        {
            if (item.Media is not TMessageMediaPaidMedia ||
                item.MessageSubType != MessageSubType.ForwardMessage ||
                item.RandomId == 0)
            {
                continue;
            }

            try
            {
                var canonicalId = await PaidMediaHelper.FindForwardAnchorAsync(mongoDatabase, item.RandomId);
                if (!string.IsNullOrEmpty(canonicalId))
                {
                    await PaidMediaHelper.SaveForwardAliasAsync(mongoDatabase, item.OwnerPeer.PeerId, item.MessageId, canonicalId!);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Failed to anchor forwarded paid media: ownerPeerId={OwnerPeerId}, msgId={MsgId}",
                    item.OwnerPeer.PeerId, item.MessageId);
            }
        }
    }

    private static bool IsGiftAction(IMessageAction? action) => action is TMessageActionStarGift
        or TMessageActionStarGiftUnique or TMessageActionStarGiftPurchaseOffer or TMessageActionStarGiftPurchaseOfferDeclined;

    /// <summary>
    /// Records which message delivered a gift. The recipient's copy addresses the gift through
    /// <c>inputSavedStarGiftUser.msg_id</c>; the sender's copy is kept so both bubbles can be edited.
    /// See https://corefork.telegram.org/api/gifts
    /// </summary>
    private async Task AnchorGiftAsync(MessageItem item, bool inbox)
    {
        var col = mongoDatabase.GetCollection<SavedStarGiftDocument>("saved-star-gifts");
        var f = Builders<SavedStarGiftDocument>.Filter;
        var match = f.Or(
            f.Eq(d => d.MessageRandomId, item.RandomId),
            f.And(f.Eq(d => d.RandomId, item.RandomId), f.Eq(d => d.IsUnique, false)));
        var ownerId = item.OwnerPeer.PeerId;
        if (MyTelegram.Messenger.Services.PeerKindHelper.IsSystemUserId(ownerId))
        {
            return;
        }

        var gift = await col.Find(match).FirstOrDefaultAsync();
        if (gift == null)
        {
            return;
        }

        if (gift.OwnerChannelId == 0 && gift.OwnerUserId == ownerId)
        {
            await col.UpdateOneAsync(f.Eq(d => d.Id, gift.Id), Builders<SavedStarGiftDocument>.Update
                .Set(d => d.MessageId, item.MessageId)
                .Set(d => d.MessagePeerUserId, item.ToPeer.PeerId == ownerId ? item.SenderPeer.PeerId : item.ToPeer.PeerId));
            if (item.MessageAction is TMessageActionStarGiftUnique { Upgrade: true } && gift.UpgradedFromMessageId > 0)
            {
                await MarkUpgradedAsync(ownerId, gift.UpgradedFromMessageId, item.MessageId);
            }
        }
        else
        {
            await col.UpdateOneAsync(f.Eq(d => d.Id, gift.Id), Builders<SavedStarGiftDocument>.Update
                .Set(d => d.SenderMessageId, item.MessageId)
                .Set(d => d.SenderMessageOwnerId, ownerId));
            if (item.MessageAction is TMessageActionStarGiftUnique { Upgrade: true } &&
                gift.UpgradedFromSenderOwnerId == ownerId && gift.UpgradedFromSenderMessageId > 0)
            {
                await MarkUpgradedAsync(ownerId, gift.UpgradedFromSenderMessageId, item.MessageId);
            }
        }
    }

    /// <summary>Marks the original gift bubble as upgraded and links it to the upgrade message.</summary>
    private Task MarkUpgradedAsync(long ownerId, int originalMessageId, int upgradeMessageId) =>
        StarGiftMessageEdits.UpdateAsync(queryProcessor, commandBus, logger, ownerId, originalMessageId, action =>
        {
            if (action is not TMessageActionStarGift a) return null;
            a.Upgraded = true;
            a.UpgradeMsgId = upgradeMessageId;
            a.CanUpgrade = false;
            a.PrepaidUpgradeHash = null;
            return a;
        });

    /// <summary>
    /// Belt-and-braces anchoring for legacy giveaways that still had <c>MsgId = 0</c> at launch time:
    /// records the actual channel message id on <c>giveaways</c> and <c>channel_boosts</c>.
    /// </summary>
    private async Task AnchorGiveawayAsync(MessageItem item)
    {
        if (item.ToPeer.PeerType != PeerType.Channel || item.MessageId <= 0 || item.RandomId == 0)
        {
            return;
        }

        var giveawayCol = mongoDatabase.GetCollection<BsonDocument>("giveaways");
        var fb = Builders<BsonDocument>.Filter;
        var doc = await giveawayCol.Find(
            fb.And(
                fb.Eq("ChannelId", item.ToPeer.PeerId),
                fb.Or(
                    fb.Eq("MessageRandomId", item.RandomId),
                    fb.Eq("RandomId", item.RandomId)))).FirstOrDefaultAsync();

        if (doc == null)
        {
            return;
        }

        var currentMsgId = doc.TryGetValue("MsgId", out var m) && m.IsNumeric ? m.ToInt32() : 0;
        if (currentMsgId <= 0)
        {
            await giveawayCol.UpdateOneAsync(
                fb.Eq("_id", doc["_id"]),
                Builders<BsonDocument>.Update.Set("MsgId", item.MessageId));

            var giveawayKey = doc["_id"].ToString() ?? string.Empty;
            if (!string.IsNullOrEmpty(giveawayKey))
            {
                await mongoDatabase.GetCollection<BsonDocument>("channel_boosts").UpdateManyAsync(
                    fb.Eq("GiveawayId", giveawayKey),
                    Builders<BsonDocument>.Update.Set("GiveawayMsgId", item.MessageId));
            }
        }
    }

    /// <summary>
    /// Hydrates additional channels and winner users referenced by giveaway media / gift-code / prize-stars
    /// actions into live <see cref="TUpdates"/> payloads so clients render cards immediately without a round-trip.
    /// </summary>
    private async Task EnrichGiveawayPeersAsync(
        IReadOnlyList<MessageItem> items,
        IRequestWithAccessHashKeyId request,
        IUpdates updates)
    {
        if (updates is not TUpdates tUpdates || items.Count == 0)
        {
            return;
        }

        var extraChannelIds = new HashSet<long>();
        var extraUserIds = new HashSet<long>();

        foreach (var item in items)
        {
            switch (item.Media)
            {
                case TMessageMediaGiveaway mg when mg.Channels != null:
                    foreach (var cid in mg.Channels)
                    {
                        extraChannelIds.Add(cid);
                    }
                    break;

                case TMessageMediaGiveawayResults mgr:
                    extraChannelIds.Add(mgr.ChannelId);
                    if (mgr.Winners != null)
                    {
                        foreach (var uid in mgr.Winners)
                        {
                            extraUserIds.Add(uid);
                        }
                    }
                    break;
            }

            switch (item.MessageAction)
            {
                case TMessageActionGiftCode { BoostPeer: TPeerChannel giftCh }:
                    extraChannelIds.Add(giftCh.ChannelId);
                    break;

                case TMessageActionPrizeStars { BoostPeer: TPeerChannel prizeCh }:
                    extraChannelIds.Add(prizeCh.ChannelId);
                    break;
            }
        }

        if (extraChannelIds.Count > 0)
        {
            var existingChatIds = tUpdates.Chats.Select(c => c.Id).ToHashSet();
            var missingChannelIds = extraChannelIds.Where(id => id > 0 && !existingChatIds.Contains(id)).ToList();
            if (missingChannelIds.Count > 0)
            {
                var channels = await channelAppService.GetListAsync(missingChannelIds);
                var photos = await photoAppService.GetPhotosAsync(channels);
                var photoMap = photos.ToDictionary(p => p.PhotoId);
                foreach (var ch in channels)
                {
                    photoMap.TryGetValue(ch.PhotoId ?? 0, out var photo);
                    SetChannelInfo(request, tUpdates, ch, photo);
                }
            }
        }

        if (extraUserIds.Count > 0)
        {
            var existingUserIds = tUpdates.Users.Select(u => u.Id).ToHashSet();
            var missingUserIds = extraUserIds.Where(id => id > 0 && !existingUserIds.Contains(id)).ToList();
            if (missingUserIds.Count > 0)
            {
                var users = await userConverterService.GetUserListAsync(request, missingUserIds);
                if (users != null)
                {
                    foreach (var u in users)
                    {
                        if (tUpdates.Users.All(existing => existing.Id != u.Id))
                        {
                            tUpdates.Users.Add(u);
                        }
                    }
                }
            }
        }
    }

    private async Task EnrichSavedAndForwardedPeersAsync(
        IReadOnlyCollection<MessageItem> items,
        IRequestWithAccessHashKeyId request,
        IUpdates updates)
    {
        if (updates is not TUpdates tUpdates || items.Count == 0)
        {
            return;
        }

        var extraUserIds = new HashSet<long>();
        var extraChannelIds = new HashSet<long>();

        void AddPeer(Peer? peer)
        {
            if (peer == null || peer.PeerId <= 0)
            {
                return;
            }

            if (peer.PeerType == PeerType.Channel)
            {
                extraChannelIds.Add(peer.PeerId);
            }
            else if (peer.PeerType is PeerType.User or PeerType.Self)
            {
                extraUserIds.Add(peer.PeerId);
            }
        }

        void AddTlPeer(IPeer? tlPeer)
        {
            switch (tlPeer)
            {
                case TPeerUser u when u.UserId > 0:
                    extraUserIds.Add(u.UserId);
                    break;
                case TPeerChannel ch when ch.ChannelId > 0:
                    extraChannelIds.Add(ch.ChannelId);
                    break;
            }
        }

        foreach (var item in items)
        {
            AddPeer(item.SavedPeerId);
            if (item.ViaBotId is > 0 and var viaBotId)
            {
                extraUserIds.Add(viaBotId);
            }
            if (item.FwdHeader != null)
            {
                AddPeer(item.FwdHeader.FromId);
                AddPeer(item.FwdHeader.SavedFromPeer);
                AddPeer(item.FwdHeader.SavedFromId);
            }

            if (item.MessageAction is TMessageActionManagedBotCreated managedBotCreated && managedBotCreated.BotId > 0)
            {
                extraUserIds.Add(managedBotCreated.BotId);
            }
            else if (item.MessageAction is TMessageActionRequestedPeer requestedPeer && requestedPeer.Peers != null)
            {
                foreach (var p in requestedPeer.Peers)
                {
                    AddTlPeer(p);
                }
            }
            else if (item.MessageAction is TMessageActionRequestedPeerSentMe requestedPeerSentMe &&
                     requestedPeerSentMe.Peers != null)
            {
                foreach (var p in requestedPeerSentMe.Peers)
                {
                    switch (p)
                    {
                        case TRequestedPeerUser rpu when rpu.UserId > 0:
                            extraUserIds.Add(rpu.UserId);
                            break;
                        case TRequestedPeerChannel rpc when rpc.ChannelId > 0:
                            extraChannelIds.Add(rpc.ChannelId);
                            break;
                    }
                }
            }

            // A gift can start a private chat before the sender has cached the recipient.
            // Include both users in the push and in the stored update for getDifference.
            if (item.IsOut && item.ToPeer.PeerType == PeerType.User &&
                item.MessageAction is TMessageActionStarGift or TMessageActionGiftStars)
            {
                AddPeer(item.SenderPeer);
                AddPeer(item.ToPeer);
            }

            if (item.MessageAction is TMessageActionSetChatTheme setChatThemeAction)
            {
                AddPeer(item.SenderPeer);
                AddPeer(item.ToPeer);

                if (setChatThemeAction.Theme is TChatThemeUniqueGift { Gift: TStarGiftUnique themeGift })
                {
                    AddTlPeer(themeGift.OwnerId);
                    AddTlPeer(themeGift.ThemePeer);
                    foreach (var orig in themeGift.Attributes.OfType<TStarGiftAttributeOriginalDetails>())
                    {
                        AddTlPeer(orig.SenderId);
                        AddTlPeer(orig.RecipientId);
                    }
                }
            }

            if (item.Media is TMessageMediaWebPage webPageMedia)
            {
                WebPagePeerCollector.CollectInto(webPageMedia.Webpage, extraUserIds, extraChannelIds);
            }
        }

        if (extraChannelIds.Count > 0)
        {
            var existingChatIds = tUpdates.Chats.Select(c => c.Id).ToHashSet();
            var missingChannelIds = extraChannelIds.Where(id => id > 0 && !existingChatIds.Contains(id)).ToList();
            if (missingChannelIds.Count > 0)
            {
                var channels = await channelAppService.GetListAsync(missingChannelIds);
                var photos = await photoAppService.GetPhotosAsync(channels);
                var photoMap = photos.ToDictionary(p => p.PhotoId);
                foreach (var ch in channels)
                {
                    photoMap.TryGetValue(ch.PhotoId ?? 0, out var photo);
                    SetChannelInfo(request, tUpdates, ch, photo);
                }
            }
        }

        if (extraUserIds.Count > 0)
        {
            var existingUserIds = tUpdates.Users.Select(u => u.Id).ToHashSet();
            var missingUserIds = extraUserIds.Where(id => id > 0 && !existingUserIds.Contains(id)).ToList();
            if (missingUserIds.Count > 0)
            {
                var users = await userConverterService.GetUserListAsync(request, missingUserIds);
                if (users != null)
                {
                    foreach (var u in users)
                    {
                        if (tUpdates.Users.All(existing => existing.Id != u.Id))
                        {
                            tUpdates.Users.Add(u);
                        }
                    }
                }
            }
        }
    }
}
