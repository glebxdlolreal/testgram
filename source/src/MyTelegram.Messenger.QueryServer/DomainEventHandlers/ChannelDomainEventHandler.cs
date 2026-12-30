using MyTelegram.Domain.Aggregates.ChatInvite;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Interfaces;
using TChannelParticipant = MyTelegram.Schema.TChannelParticipant;

namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

public class ChannelDomainEventHandler(
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IIdGenerator idGenerator,
    IAckCacheService ackCacheService,
    IUserAppService userAppService,
    IPhotoAppService photoAppService,
    IChannelAppService channelAppService,
    IChatEventCacheHelper chatEventCacheHelper,
    IChatConverterService chatConverterService,
    IChatInviteExportedConverterService chatInviteExportedConverterService,
    IUserConverterService userConverterService,
    IUpdatesConverterService updatesConverterService,
    IBotUpdatesSender botUpdatesSender,
    IChannelBoostLevelCache channelBoostLevelCache,
    IEventBus eventBus
    )
    : DomainEventHandlerBase(objectMessageSender,
            commandBus,
            idGenerator,
            ackCacheService),
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, DiscussionGroupUpdatedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelTitleEditedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelAboutEditedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelDefaultBannedRightsEditedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, SlowModeChangedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, PreHistoryHiddenChangedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelAdminRightsEditedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelUserNameChangedEvent>,
        //ISubscribeSynchronousTo<ChannelMemberAggregate, ChannelMemberId, ChannelMemberJoinedEvent>,
        ISubscribeSynchronousTo<ChannelMemberAggregate, ChannelMemberId, ChannelMemberBannedRightsChangedEvent>,
        ISubscribeSynchronousTo<ChannelMemberAggregate, ChannelMemberId, ChannelMemberLeftEvent>,
        ISubscribeSynchronousTo<InviteToChannelSaga, InviteToChannelSagaId, InviteToChannelCompletedSagaEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelNoForwardsChangedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelSignatureChangedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelColorUpdatedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelEmojiStatusUpdatedEvent>,
        ISubscribeSynchronousTo<ChatInviteAggregate, ChatInviteId, ChatInviteCreatedEvent>,
        //ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChatInviteRequestPendingUpdatedEvent>,
        //ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChatJoinRequestHiddenEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelDeletedEvent>,
        //ISubscribeSynchronousTo<UpdatePinnedMessageSaga, UpdatePinnedMessageSagaId, UpdatePinnedMessageCompletedSagaEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelParticipantsHiddenUpdatedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelAutotranslationUpdatedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelAntiSpamChangedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelAvailableReactionsChangedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelJoinRequestUpdatedEvent>,
        ISubscribeSynchronousTo<JoinChannelAggregate, JoinChannelId, JoinChannelRequestCreatedEvent>,
        ISubscribeSynchronousTo<ApproveJoinChannelSaga, ApproveJoinChannelSagaId, ApproveJoinChannelCompletedSagaEvent>,
        ISubscribeSynchronousTo<ImportChatInviteSaga, ImportChatInviteSagaId, ImportChatInviteCompletedSagaEvent>,
        ISubscribeSynchronousTo<JoinChannelSaga, JoinChannelSagaId, JoinChannelCompletedSagaEvent>,
        ISubscribeSynchronousTo<EditExportedChatInviteSaga, EditExportedChatInviteSagaId, EditExportedChatInviteCompletedSagaEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, MonoforumEnabledEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelBoostLevelUpdatedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelBoostsToUnblockRestrictionsUpdatedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelEmojiStickersUpdatedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelSponsoredMessagesRestrictedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelLocationEditedEvent>,
        ISubscribeSynchronousTo<ChannelAggregate, ChannelId, ChannelMainProfileTabUpdatedEvent>
{
    public Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelAboutEditedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        return SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo,
            new TBoolTrue());
    }

    public async Task HandleAsync(
        IDomainEvent<ChannelAggregate, ChannelId, ChannelAdminRightsEditedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        await NotifyUpdateChannelAsync(domainEvent.AggregateEvent.RequestInfo,
                domainEvent.AggregateEvent.ChannelId);

        var channel = await chatConverterService.GetChannelAsync(
            RequestInfo.Empty with { UserId = domainEvent.AggregateEvent.UserId },
            domainEvent.AggregateEvent.ChannelId,
            false,
            false
        );
        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>([
                new TUpdateChannel
                {
                    ChannelId = domainEvent.AggregateEvent.ChannelId
                }
            ]),
            Chats = new TVector<IChat>([channel]),
            Users = [],
            Date = DateTime.UtcNow.ToTimestamp()
        };
        await PushMessageToPeerAsync(domainEvent.AggregateEvent.UserId.ToUserPeer(), updates);
    }

    /// <summary>
    /// Tells the invoker and every channel member about the new
    /// <a href="https://corefork.telegram.org/api/emoji-status">emoji status</a>.
    /// </summary>
    public async Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelEmojiStatusUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var requestInfo = domainEvent.AggregateEvent.RequestInfo;
        var item = await GetChannelAndPhotoAsync(domainEvent.AggregateEvent.ChannelId);

        // The background expiration service publishes the same command with no client behind it;
        // NotifyUpdateChannelAsync would try to answer a request that never existed, so in that case
        // only the member push is performed.
        if (string.IsNullOrEmpty(requestInfo.ConnectionId))
        {
            var updates = updatesConverterService.ToChannelUpdates(RequestInfo.Empty,
                item.Item1, item.Item2);
            await PushUpdatesToPeerAsync(new Peer(PeerType.Channel, domainEvent.AggregateEvent.ChannelId),
                updates);

            return;
        }

        await NotifyUpdateChannelAsync(requestInfo, domainEvent.AggregateEvent.ChannelId,
            0,
            item.Item1,
            item.Item2
        );
    }

    public async Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelColorUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var item = await GetChannelAndPhotoAsync(domainEvent.AggregateEvent.ChannelId);
        await NotifyUpdateChannelAsync(domainEvent.AggregateEvent.RequestInfo, domainEvent.AggregateEvent.ChannelId,
            0,
            item.Item1,
            item.Item2
        );
    }

    public async Task HandleAsync(
        IDomainEvent<ChannelAggregate, ChannelId, ChannelDefaultBannedRightsEditedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        await NotifyUpdateChannelAsync(domainEvent.AggregateEvent.RequestInfo,
            domainEvent.AggregateEvent.ChannelId);

        // Official clients apply the new chat-wide permissions from this update instead of waiting
        // for the next channel refetch. See https://corefork.telegram.org/api/rights
        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateChatDefaultBannedRights
            {
                Peer = new TPeerChannel { ChannelId = domainEvent.AggregateEvent.ChannelId },
                DefaultBannedRights = domainEvent.AggregateEvent.DefaultBannedRights.ToChatBannedRights()!,
                Version = 0
            }),
            Users = [],
            Chats = [],
            Date = DateTime.UtcNow.ToTimestamp()
        };

        await PushUpdatesToPeerAsync(new Peer(PeerType.Channel, domainEvent.AggregateEvent.ChannelId), updates);
    }

    public async Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelDeletedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var channelId = domainEvent.AggregateEvent.ChannelId;
        channelAppService.InvalidateCache(channelId);

        var now = DateTime.UtcNow.ToTimestamp();
        var channelForbidden = new TChannelForbidden
        {
            Id = channelId,
            Broadcast = domainEvent.AggregateEvent.Broadcast,
            Megagroup = domainEvent.AggregateEvent.Megagroup,
            AccessHash = domainEvent.AggregateEvent.AccessHash,
            Title = domainEvent.AggregateEvent.Title
        };
        var updateChannel = new TUpdateChannel
        {
            ChannelId = channelId
        };
        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(updateChannel),
            Users = [],
            Chats = new TVector<IChat>(channelForbidden),
            Date = now
        };
        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, updates);
        await PushUpdatesToPeerAsync(domainEvent.AggregateEvent.RequestInfo.UserId.ToUserPeer(), updates,
            excludeAuthKeyId: domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId);
        await PushUpdatesToPeerAsync(channelId.ToChannelPeer(), updates,
            excludeUserId: domainEvent.AggregateEvent.RequestInfo.UserId);
    }

    public async Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelNoForwardsChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var requestInfo = domainEvent.AggregateEvent.RequestInfo;
        var channelId = domainEvent.AggregateEvent.ChannelId;
        channelAppService.InvalidateCache(channelId);

        var channel = await chatConverterService.GetChannelAsync(requestInfo, channelId, false, false);
        var now = DateTime.UtcNow.ToTimestamp();
        var selfUpdates = new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateChannel { ChannelId = channelId }),
            Chats = new TVector<IChat>(channel),
            Users = [],
            Date = now
        };
        await SendRpcMessageToClientAsync(requestInfo, selfUpdates);
        await PushUpdatesToPeerAsync(requestInfo.UserId.ToUserPeer(), selfUpdates,
            excludeAuthKeyId: requestInfo.PermAuthKeyId);

        var bareUpdates = new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateChannel { ChannelId = channelId }),
            Chats = [],
            Users = [],
            Date = now
        };
        await PushUpdatesToPeerAsync(channelId.ToChannelPeer(), bareUpdates,
            excludeUserId: requestInfo.UserId);
    }

    public async Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelSignatureChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var requestInfo = domainEvent.AggregateEvent.RequestInfo;
        var channelId = domainEvent.AggregateEvent.ChannelId;
        channelAppService.InvalidateCache(channelId);
        var (channelReadModel, photoReadModel) = await GetChannelAndPhotoAsync(channelId);
        // The rpc result carries the channel with the new signature flags, the other members get updateChannel
        await NotifyUpdateChannelAsync(requestInfo, channelId,
            channelReadModel: channelReadModel, channelPhotoReadModel: photoReadModel);

        // The other devices of the requester are excluded from the member broadcast above
        var updatesForRequester = updatesConverterService.ToChannelUpdates(requestInfo, channelReadModel, photoReadModel);
        await PushUpdatesToPeerAsync(requestInfo.UserId.ToUserPeer(), updatesForRequester,
            excludeAuthKeyId: requestInfo.PermAuthKeyId, skipSaveUpdates: true);
    }

    public async Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelTitleEditedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        await NotifyUpdateChannelAsync(domainEvent.AggregateEvent.RequestInfo with { ReqMsgId = 0 },
                domainEvent.AggregateEvent.ChannelId);
    }

    public async Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelUserNameChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var requestInfo = domainEvent.AggregateEvent.RequestInfo;
        await SendRpcMessageToClientAsync(requestInfo, new TBoolTrue());

        // channels.updateUsername answers with a Bool, so the members only learn that the public link
        // changed from updateChannel. See https://corefork.telegram.org/api/peers#handling-updates
        var channelId = domainEvent.AggregateEvent.ChannelId;
        channelAppService.InvalidateCache(channelId);
        var channelReadModel = await channelAppService.GetAsync(channelId);
        // The channel object carries per-user fields (creator, admin_rights), so creator and admins
        // get their own copy; a generic copy would drop their rights on the client.
        var adminUserIds = channelReadModel.AdminList.Select(p => p.UserId)
            .Append(channelReadModel.CreatorId)
            .Distinct()
            .ToList();
        foreach (var adminUserId in adminUserIds)
        {
            var channelForAdmin = await chatConverterService.GetChannelAsync(
                RequestInfo.Empty with { UserId = adminUserId }, channelId, false, false);
            await PushUpdatesToPeerAsync(adminUserId.ToUserPeer(), CreateUpdateChannelUpdates(channelId, channelForAdmin));
        }

        var channel = await chatConverterService.GetChannelAsync(RequestInfo.Empty, channelId, false, false);
        await PushUpdatesToPeerAsync(channelId.ToChannelPeer(), CreateUpdateChannelUpdates(channelId, channel),
            excludeUserIds: adminUserIds);
    }

    private static TUpdates CreateUpdateChannelUpdates(long channelId, IChat channel)
    {
        return new TUpdates
        {
            Updates = [new TUpdateChannel { ChannelId = channelId }],
            Users = [],
            Chats = [channel],
            Date = DateTime.UtcNow.ToTimestamp()
        };
    }

    //public async Task HandleAsync(
    //    IDomainEvent<ChannelAggregate, ChannelId, ChatInviteRequestPendingUpdatedEvent> domainEvent,
    //    CancellationToken cancellationToken)
    //{
    //    // We should notify all channel admins to approve the request after chatInvites imported 
    //    var update = new TUpdatePendingJoinRequests
    //    {
    //        Peer = new TPeerChannel
    //        {
    //            ChannelId = domainEvent.AggregateEvent.ChannelId
    //        },
    //        RequestsPending = domainEvent.AggregateEvent.RequestsPending ?? 0,
    //        RecentRequesters = new TVector<long>(domainEvent.AggregateEvent.RecentRequesters)
    //    };

    //    var updates = new TUpdates
    //    {
    //        Updates = new TVector<IUpdate>(update),
    //        Chats = [],
    //        Date = DateTime.UtcNow.ToTimestamp(),
    //        Users = []
    //    };

    //    foreach (var userId in domainEvent.AggregateEvent.ChannelAdmins)
    //    {
    //        await PushMessageToPeerAsync(new Peer(PeerType.User, userId), updates);
    //    }
    //}

    //public Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChatJoinRequestHiddenEvent> domainEvent,
    //    CancellationToken cancellationToken)
    //{
    //    var update = new TUpdateChannel
    //    {
    //        ChannelId = domainEvent.AggregateEvent.ChannelId
    //    };
    //    var updates = new TUpdates
    //    {
    //        Chats = [],
    //        Date = DateTime.UtcNow.ToTimestamp(),
    //        Updates = new TVector<IUpdate>(update),
    //        Users = []
    //    };

    //    return SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, updates);
    //}

    public async Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, DiscussionGroupUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var e = domainEvent.AggregateEvent;
        await SendRpcMessageToClientAsync(e.RequestInfo, new TBoolTrue());

        // The comment button on the channel and the "linked channel" bar in the group both come from
        // the channel object, so every side of the change has to be pushed out; otherwise clients only
        // notice after a restart. See https://corefork.telegram.org/api/discussion
        var notifyInfo = e.RequestInfo with { ReqMsgId = 0 };
        await NotifyUpdateChannelAsync(notifyInfo, e.BroadcastChannelId);

        if (e.GroupChannelId.HasValue)
        {
            await NotifyUpdateChannelAsync(notifyInfo, e.GroupChannelId.Value);
        }

        if (e.OldGroupChannelId.HasValue && e.OldGroupChannelId != e.GroupChannelId)
        {
            await NotifyUpdateChannelAsync(notifyInfo, e.OldGroupChannelId.Value);
        }
    }

    public async Task HandleAsync(
        IDomainEvent<ChannelAggregate, ChannelId, PreHistoryHiddenChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        await NotifyUpdateChannelAsync(domainEvent.AggregateEvent.RequestInfo,
                domainEvent.AggregateEvent.ChannelId);
    }

    public async Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, SlowModeChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        await NotifyUpdateChannelAsync(domainEvent.AggregateEvent.RequestInfo,
                domainEvent.AggregateEvent.ChannelId);
    }

    public async Task HandleAsync(
        IDomainEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberBannedRightsChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        if (!domainEvent.AggregateEvent.RequestInfo.IsSubRequest)
        {
            var channel = await chatConverterService.GetChannelAsync(domainEvent.AggregateEvent.RequestInfo,
                domainEvent.AggregateEvent.ChannelId, false, false);
            await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, new TUpdates
            {
                Chats = [channel],
                Users = [],
                Updates = [],
                Date = DateTime.UtcNow.ToTimestamp()
            });
        }

        var channelForMember = await chatConverterService.GetChannelAsync(RequestInfo.Empty with { UserId = domainEvent.AggregateEvent.MemberUserId },
            domainEvent.AggregateEvent.ChannelId,
            false,
            false);
        if (channelForMember is TChannel tChannel)
        {
            tChannel.BannedRights = domainEvent.AggregateEvent.BannedRights.ToChatBannedRights();
            tChannel.AdminRights = null;
        }

        await PushUpdatesToPeerAsync(domainEvent.AggregateEvent.MemberUserId.ToUserPeer(), new TUpdates
        {
            Chats = [channelForMember],
            Users = [],
            Updates = [new TUpdateChannel { ChannelId = domainEvent.AggregateEvent.ChannelId }],
            Date = DateTime.UtcNow.ToTimestamp()
        });
    }

    //public Task HandleAsync(
    //    IDomainEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberJoinedEvent> domainEvent,
    //    CancellationToken cancellationToken)
    //{
    //    return SendChannelUpdatedRpcResultAndNotifyChannelMembersAsync(domainEvent.AggregateEvent.ChannelId,
    //        domainEvent.AggregateEvent.MemberUserId, domainEvent.AggregateEvent.RequestInfo,
    //        domainEvent.AggregateEvent.Date);
    //}

    public async Task HandleAsync(
        IDomainEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberLeftEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var channel = await chatConverterService.GetChannelAsync(domainEvent.AggregateEvent.RequestInfo,
            domainEvent.AggregateEvent.ChannelId,
            false,
            true
        );

        var updates = new TUpdates
        {
            Updates = [new TUpdateChannel
            {
                ChannelId = domainEvent.AggregateEvent.ChannelId
            }],
            Users = [],
            Chats = [channel],
            Date = DateTime.UtcNow.ToTimestamp()
        };
        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, updates);
        await PushUpdatesToPeerAsync(domainEvent.AggregateEvent.RequestInfo.UserId.ToUserPeer(), updates,
            excludeAuthKeyId: domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId);
    }

    public Task HandleAsync(IDomainEvent<ChatInviteAggregate, ChatInviteId, ChatInviteCreatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var exportedChatInvite = chatInviteExportedConverterService
            .ToExportedChatInvite(domainEvent.AggregateEvent);
        return SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, exportedChatInvite);
    }

    public async Task HandleAsync(IDomainEvent<ChatInviteAggregate, ChatInviteId, ChatInviteImportedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        if (domainEvent.AggregateEvent.ChatInviteRequestState == ChatInviteRequestState.WaitingForApproval)
        {
            var rpcError = new TRpcError
            {
                ErrorCode = RpcErrors.RpcErrors400.InviteRequestSent.ErrorCode,
                ErrorMessage = RpcErrors.RpcErrors400.InviteRequestSent.Message
            };

            await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, rpcError);
        }
    }

    public async Task HandleAsync(
        IDomainEvent<InviteToChannelSaga, InviteToChannelSagaId, InviteToChannelCompletedSagaEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        // For a supergroup the messages.invitedUsers reply is assembled later, by the service
        // message pipeline, which does not see the saga event - hand the dropped invitees over.
        chatEventCacheHelper.AddMissingInvitees(domainEvent.AggregateEvent.RequestInfo.RequestId,
            domainEvent.AggregateEvent.MissingInviteeUserIds);

        // When domainEvent.AggregateEvent.Broadcast==false, a service message will be sent
        if (domainEvent.AggregateEvent.Broadcast || domainEvent.AggregateEvent.HasLink)
        {
            var item = await GetChannelAndPhotoAsync(domainEvent.AggregateEvent.ChannelId);

            if (domainEvent.AggregateEvent.Broadcast)
            {
                var channel = chatConverterService.ToChannel(domainEvent.AggregateEvent.RequestInfo,
                    item.Item1,
                    item.Item2,
                    null,
                    false
                );
                var date = DateTime.UtcNow.ToTimestamp();
                var invitedUsers = new TInvitedUsers
                {
                    Updates = new TUpdates
                    {
                        Updates = [],
                        Users = [],
                        Chats = [channel],
                        Date = date
                    },
                    MissingInvitees = ToMissingInvitees(domainEvent.AggregateEvent.MissingInviteeUserIds)
                };
                await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, invitedUsers);
            }

            foreach (var userId in domainEvent.AggregateEvent.MemberUserIds)
            {
                await NotifyUpdateChannelAsync(
                    domainEvent.AggregateEvent.RequestInfo with { ReqMsgId = 0 },
                    domainEvent.AggregateEvent.ChannelId,
                    userId,
                    item.Item1,
                    item.Item2,
                    pts: 0
                );
            }

            // Notify all bots
            if (item.Item1.Bots.Count > 0)
            {
                var updatesForBots = await CreateUpdateChannelParticipantUpdatesAsync(domainEvent.AggregateEvent);
                foreach (var botUserId in item.Item1.Bots)
                {
                    await PushUpdatesToPeerAsync(botUserId.ToUserPeer(), updatesForBots);
                }
            }
        }
    }

    private async Task<IUpdates> CreateUpdateChannelParticipantUpdatesAsync(InviteToChannelCompletedSagaEvent aggregateEvent)
    {
        var date = DateTime.UtcNow.ToTimestamp();

        var updates = new TUpdates
        {
            Updates = [],
            Users = [],
            Chats = [],
            Date = date,
        };
        foreach (var userId in aggregateEvent.MemberUserIds)
        {
            var updateChannelParticipant = new TUpdateChannelParticipant
            {
                ChannelId = aggregateEvent.ChannelId,
                Date = date,
                UserId = userId,
                ViaChatlist = false,
                NewParticipant = new TChannelParticipant
                {
                    UserId = userId,
                    Date = date
                }
            };

            switch (aggregateEvent.ChatJoinType)
            {
                case ChatJoinType.InvitedByAdmin:
                case ChatJoinType.ByRequest:
                    updateChannelParticipant.ActorId = aggregateEvent.RequestInfo.UserId;

                    break;
                case ChatJoinType.BySelf:
                case ChatJoinType.ByLink:
                    updateChannelParticipant.ActorId = userId;

                    break;
            }

            updates.Updates.Add(updateChannelParticipant);
        }

        var channel = await chatConverterService.GetChannelAsync(RequestInfo.Empty, aggregateEvent.ChannelId, false, false);
        updates.Chats.Add(channel);

        var userReadModels = await userAppService.GetListAsync(aggregateEvent.MemberUserIds.ToList());
        var photoReadModels = await photoAppService.GetPhotosAsync(userReadModels);

        var users = userConverterService.ToUserList(RequestInfo.Empty, userReadModels, photoReadModels, [], []);

        updates.Users = new TVector<IUser>(users);

        return updates;
    }

    //public async Task HandleAsync(
    //    IDomainEvent<UpdatePinnedMessageSaga, UpdatePinnedMessageSagaId, UpdatePinnedMessageCompletedSagaEvent> domainEvent,
    //    CancellationToken cancellationToken)
    //{
    //    var r = updatesConverterService.ToSelfUpdatePinnedMessageUpdates(domainEvent.AggregateEvent);
    //    if (domainEvent.AggregateEvent.PmOneSide || domainEvent.AggregateEvent.ShouldReplyRpcResult)
    //    {
    //        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo,
    //            r,
    //            domainEvent.AggregateEvent.SenderPeerId,
    //            domainEvent.AggregateEvent.Pts,
    //            domainEvent.AggregateEvent.ToPeer.PeerType
    //        );
    //        await PushUpdatesToPeerAsync(
    //            new Peer(PeerType.User, domainEvent.AggregateEvent.OwnerPeerId),
    //            r,
    //            pts: domainEvent.AggregateEvent.Pts);
    //    }

    //    var updates = updatesConverterService.ToUpdatePinnedMessageUpdates(domainEvent.AggregateEvent);
    //    if (domainEvent.AggregateEvent.ToPeer.PeerType == PeerType.Channel)
    //    {
    //        //var (channelReadModel, photoReadModel) =
    //        //    await GetChannelAsync(domainEvent.AggregateEvent.ToPeer.PeerId);
    //    }

    //    await PushUpdatesToPeerAsync(
    //        domainEvent.AggregateEvent.ToPeer.PeerType == PeerType.Channel
    //            ? new Peer(PeerType.Channel, domainEvent.AggregateEvent.OwnerPeerId)
    //            : new Peer(PeerType.User, domainEvent.AggregateEvent.OwnerPeerId),
    //        updates,
    //        excludeUserId: domainEvent.AggregateEvent.SenderPeerId,
    //        pts: domainEvent.AggregateEvent.Pts
    //    );

    //    if (domainEvent.AggregateEvent.ToPeer.PeerType == PeerType.Channel)
    //    {
    //        await NotifyUpdateChannelAsync(domainEvent.AggregateEvent.RequestInfo,
    //            domainEvent.AggregateEvent.ToPeer.PeerId);
    //    }
    //}

    public Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelCreatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        chatEventCacheHelper.Add(domainEvent.AggregateEvent);
        return Task.CompletedTask;
    }

    //public Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, StartInviteToChannelEvent> domainEvent,
    //    CancellationToken cancellationToken)
    //{
    //    chatEventCacheHelper.Add(domainEvent.AggregateEvent);
    //    return Task.CompletedTask;
    //}

    private async Task<(IChannelReadModel, IPhotoReadModel?)> GetChannelAndPhotoAsync(long channelId)
    {
        var channelReadModel = await channelAppService.GetAsync(channelId);
        var photoReadModel = channelReadModel.PhotoId.HasValue
            ? await photoAppService.GetAsync(channelReadModel.PhotoId.Value)
            : null;

        return (channelReadModel, photoReadModel);
    }

    private async Task NotifyUpdateChannelAsync(RequestInfo requestInfo,
        long channelId,
        long memberUserId = 0,
        IChannelReadModel? channelReadModel = null,
        IPhotoReadModel? channelPhotoReadModel = null,
        int pts = 0,
        bool bareChannelUpdate = false
    )
    {
        if (bareChannelUpdate)
        {
            // A channel object carries caller-specific rights. Fan out only the invalidation,
            // and let each recipient reload channelFull using its own permissions.
            var invalidation = new TUpdates
            {
                Updates = new TVector<IUpdate>(new TUpdateChannel { ChannelId = channelId }),
                Users = [],
                Chats = [],
                Date = DateTime.UtcNow.ToTimestamp(),
                Seq = 0
            };
            await SendRpcMessageToClientAsync(requestInfo, invalidation);
            await PushUpdatesToPeerAsync(new Peer(PeerType.User, requestInfo.UserId), invalidation,
                excludeAuthKeyId: requestInfo.PermAuthKeyId);
            await PushUpdatesToPeerAsync(new Peer(PeerType.Channel, channelId), invalidation,
                excludeUserId: requestInfo.UserId);
            return;
        }

        if (channelReadModel == null)
        {
            var item = await GetChannelAndPhotoAsync(channelId);
            channelReadModel = item.Item1;
            channelPhotoReadModel = item.Item2;
        }

        var selfUserId = requestInfo.UserId;
        if (memberUserId != 0)
        {
            selfUserId = memberUserId;
        }

        var updates = updatesConverterService.ToChannelUpdates(requestInfo, channelReadModel, channelPhotoReadModel);
        var updatesForMember = updatesConverterService.ToChannelUpdates(RequestInfo.Empty with { UserId = memberUserId }, channelReadModel, channelPhotoReadModel);

        await SendRpcMessageToClientAsync(requestInfo, updates);
        if (memberUserId != 0)
        {
            await PushUpdatesToPeerAsync(new Peer(PeerType.Channel, channelId),
                updatesForMember,
                onlySendToUserId: memberUserId,
                pts: pts);
        }
        else
        {
            if (requestInfo.UserId != 0 && requestInfo.ReqMsgId != 0)
            {
                await PushUpdatesToPeerAsync(
                    new Peer(PeerType.User, requestInfo.UserId),
                    updates,
                    excludeAuthKeyId: requestInfo.PermAuthKeyId,
                    skipSaveUpdates: true);
            }

            await PushUpdatesToPeerAsync(new Peer(PeerType.Channel, channelId),
                updatesForMember,
                excludeUserId: requestInfo.UserId
            );
        }
    }

    private async Task SendChannelUpdatedRpcResultAndNotifyChannelMembersAsync(long channelId,
                long channelMemberUserId,
        RequestInfo requestInfo,
        int date
    )
    {
        var channel =
            await chatConverterService.GetChannelAsync(requestInfo with { UserId = channelMemberUserId }, channelId, false, false);

        var updates = new TUpdates
        {
            Chats = new TVector<IChat>(channel),
            Date = date,
            Seq = 0,
            Users = [],
            Updates = []
        };

        await SendRpcMessageToClientAsync(requestInfo, updates);
        await NotifyUpdateChannelAsync(requestInfo with { ReqMsgId = 0 }, channelId);
    }
    public Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelAntiSpamChangedEvent> domainEvent, CancellationToken cancellationToken)
    {
        // The toggle command runs inside this process, and locally committed events never reach the
        // cached read model updater (only RabbitMQ deliveries do). Without this, getFullChannel kept
        // serving the stale channelFull.antispam until the process restarted.
        channelAppService.InvalidateCache(domainEvent.AggregateEvent.ChannelId);
        return NotifyUpdateChannelAsync(domainEvent.AggregateEvent.RequestInfo,
            domainEvent.AggregateEvent.ChannelId, bareChannelUpdate: true);
    }

    public Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelParticipantsHiddenUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        return NotifyUpdateChannelAsync(domainEvent.AggregateEvent.RequestInfo, domainEvent.AggregateEvent.ChannelId);
    }
    /// <summary>
    /// Answers channels.toggleAutotranslation and tells the other sessions, which is what carries the
    /// new channel.autotranslation flag to them.
    /// See https://corefork.telegram.org/api/translation#autotranslation-for-channels
    /// </summary>
    public Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelAutotranslationUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        return NotifyUpdateChannelAsync(domainEvent.AggregateEvent.RequestInfo, domainEvent.AggregateEvent.ChannelId);
    }
    public async Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelAvailableReactionsChangedEvent> domainEvent, CancellationToken cancellationToken)
    {
        var e = domainEvent.AggregateEvent;
        channelAppService.InvalidateCache(e.ChannelId);
        await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(e.ChannelId));
        await NotifyUpdateChannelAsync(e.RequestInfo, e.ChannelId, bareChannelUpdate: true);
    }
    public Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelJoinRequestUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        return NotifyUpdateChannelAsync(domainEvent.AggregateEvent.RequestInfo, domainEvent.AggregateEvent.ChannelId);
    }
    public async Task HandleAsync(
        IDomainEvent<JoinChannelAggregate, JoinChannelId, JoinChannelRequestCreatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo,
            RpcErrors.RpcErrors400.InviteRequestSent.ToRpcError());
        var channelId = domainEvent.AggregateEvent.ChannelId;
        await NotifyChannelAdminUpdatePendingJoinRequestsAsync(channelId);
        await NotifyBotAdminsChatInviteRequesterAsync(domainEvent.AggregateEvent);
    }

    /// <summary>
    /// Bot admins do not receive updatePendingJoinRequests; the spec gives them one
    /// updateBotChatInviteRequester per request instead.
    /// See https://corefork.telegram.org/api/invites#join-requests
    /// </summary>
    private async Task NotifyBotAdminsChatInviteRequesterAsync(JoinChannelRequestCreatedEvent aggregateEvent)
    {
        var channelId = aggregateEvent.ChannelId;
        var botMembers = await queryProcessor.ProcessAsync(new GetBotMembersByChannelIdQuery(channelId));
        if (botMembers.Count == 0)
        {
            return;
        }

        var channelReadModel = await channelAppService.GetAsync(channelId);
        var botAdminIds = botMembers
            .Select(p => p.UserId)
            .Where(botId => channelReadModel.AdminList.Any(a => a.UserId == botId && a.AdminRights.InviteUsers))
            .ToList();

        if (botAdminIds.Count == 0)
        {
            return;
        }

        if (aggregateEvent.InviteId is not > 0)
        {
            return;
        }

        var chatInviteReadModel = await queryProcessor.ProcessAsync(
            new GetChatInviteByInviteIdQuery(channelId, aggregateEvent.InviteId.Value));
        if (chatInviteReadModel == null)
        {
            return;
        }

        var invite = chatInviteExportedConverterService.ToExportedChatInvite(chatInviteReadModel);
        var userReadModel = await userAppService.GetAsync(aggregateEvent.UserId);
        var users = await userConverterService.GetUserListAsync(RequestInfo.Empty, [aggregateEvent.UserId]);

        foreach (var botId in botAdminIds)
        {
            await botUpdatesSender.PushUpdateToBotAsync(botId,
                qts => new TUpdateBotChatInviteRequester
                {
                    Peer = channelId.ToChannelPeer().ToPeer(),
                    Date = aggregateEvent.Date,
                    UserId = aggregateEvent.UserId,
                    About = userReadModel?.About ?? string.Empty,
                    Invite = invite,
                    Qts = qts
                },
                [.. users]);
        }
    }

    public async Task HandleAsync(IDomainEvent<ApproveJoinChannelSaga, ApproveJoinChannelSagaId, ApproveJoinChannelCompletedSagaEvent> domainEvent, CancellationToken cancellationToken)
    {
        var channel = await chatConverterService.GetChannelAsync(domainEvent.AggregateEvent.RequestInfo,
            domainEvent.AggregateEvent.ChannelId, false, false);
        var updates = new TUpdates
        {
            Updates = [],
            Users = [],
            Chats = [channel],
            Date = DateTime.UtcNow.ToTimestamp()
        };

        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, updates);

        // After joining a supergroup, a service message will be sent, so there is no need to notify current joiner.
        // After joining a channel, no service message will be sent, so it is necessary to notify the current joiner.
        if (domainEvent.AggregateEvent.Approved && domainEvent.AggregateEvent.Broadcast)
        {
            var channelForJoinedMember = await chatConverterService.GetChannelAsync(
                RequestInfo.Empty with { UserId = domainEvent.AggregateEvent.UserId },
                domainEvent.AggregateEvent.ChannelId, false, false);
            var updatesForJoinedMember = new TUpdates
            {
                Updates = [new TUpdateChannel
                {
                    ChannelId=domainEvent.AggregateEvent.ChannelId
                }],
                Users = [],
                Chats = [channelForJoinedMember],
                Date = DateTime.UtcNow.ToTimestamp()
            };
            await PushUpdatesToPeerAsync(domainEvent.AggregateEvent.UserId.ToUserPeer(), updatesForJoinedMember);
        }

        await NotifyChannelAdminUpdatePendingJoinRequestsAsync(domainEvent.AggregateEvent.ChannelId);
    }

    /// <summary>
    /// Users that could not be invited because of their privacy settings. Reporting them lets the
    /// rest of the invite succeed instead of failing the whole request.
    /// See https://corefork.telegram.org/api/invites#direct-invites
    /// </summary>
    private static TVector<IMissingInvitee> ToMissingInvitees(IReadOnlyCollection<long> userIds)
    {
        return [.. userIds.Select(userId => new TMissingInvitee { UserId = userId })];
    }

    private async Task NotifyChannelAdminUpdatePendingJoinRequestsAsync(long channelId)
    {
        var pendingRequestsCount =
            await queryProcessor.ProcessAsync(new GetPendingRequestsCountQuery(channelId));
        var recentRequesters =
            await queryProcessor.ProcessAsync(
                new GetRecentRequestUserIdListQuery(channelId, 5));
        var channelReadModel = await channelAppService.GetAsync(channelId);
        var updatePendingJoinRequests = new TUpdatePendingJoinRequests
        {
            Peer = channelId.ToChannelPeer().ToPeer(),
            RecentRequesters = [.. recentRequesters],
            RequestsPending = pendingRequestsCount
        };
        var users = await userConverterService.GetUserListAsync(RequestInfo.Empty, [.. recentRequesters]);

        var updates = new TUpdates
        {
            Updates = [updatePendingJoinRequests],
            Users = [.. users],
            Chats = [],
            Date = DateTime.UtcNow.ToTimestamp()
        };
        foreach (var chatAdmin in channelReadModel.AdminList)
        {
            if (chatAdmin.AdminRights.InviteUsers)
            {
                await PushUpdatesToPeerAsync(chatAdmin.UserId.ToUserPeer(), updates);
            }
        }
    }

    public async Task HandleAsync(IDomainEvent<ImportChatInviteSaga, ImportChatInviteSagaId, ImportChatInviteCompletedSagaEvent> domainEvent, CancellationToken cancellationToken)
    {
        // Notify only the joining user when they join a channel. In supergroups, a join notification will be sent to everyone.
        if (domainEvent.AggregateEvent.Broadcast)
        {
            var channel = await chatConverterService.GetChannelAsync(domainEvent.AggregateEvent.RequestInfo,
                domainEvent.AggregateEvent.ChannelId, false, false);
            var updates = new TUpdates
            {
                Updates = [],
                Users = [],
                Chats = [channel],
                Date = DateTime.UtcNow.ToTimestamp()
            };
            var result = new TChatInviteJoinResultOk
            {
                Updates = updates
            };

            await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, result);
            await PushUpdatesToPeerAsync(domainEvent.AggregateEvent.RequestInfo.UserId.ToUserPeer(), updates,
                excludeAuthKeyId: domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId);
        }
    }

    public async Task HandleAsync(IDomainEvent<JoinChannelSaga, JoinChannelSagaId, JoinChannelCompletedSagaEvent> domainEvent, CancellationToken cancellationToken)
    {
        if (domainEvent.AggregateEvent.Broadcast)
        {
            var channel = await chatConverterService.GetChannelAsync(domainEvent.AggregateEvent.RequestInfo,
                domainEvent.AggregateEvent.ChannelId, false, false);
            var updates = new TUpdates
            {
                Updates = [new TUpdateChannel
                {
                    ChannelId=domainEvent.AggregateEvent.ChannelId
                }],
                Users = [],
                Chats = [channel],
                Date = DateTime.UtcNow.ToTimestamp()
            };
            var joinResult = new TChatInviteJoinResultOk
            {
                Updates = updates
            };

            await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, joinResult);
            await PushUpdatesToPeerAsync(domainEvent.AggregateEvent.RequestInfo.UserId.ToUserPeer(), updates,
                excludeAuthKeyId: domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId);
        }
    }

    public Task HandleAsync(IDomainEvent<EditExportedChatInviteSaga, EditExportedChatInviteSagaId, EditExportedChatInviteCompletedSagaEvent> domainEvent, CancellationToken cancellationToken)
    {
        var aggregateEvent = domainEvent.AggregateEvent.ChatInviteEditedEvent;
        var requestInfo = domainEvent.AggregateEvent.ChatInviteEditedEvent.RequestInfo;
        if (aggregateEvent is { Permanent: true, Revoked: true })
        {
            var invite = chatInviteExportedConverterService
                .ToExportedChatInvite(domainEvent.AggregateEvent.ChatInviteEditedEvent,
                    domainEvent.AggregateEvent.ChatInviteEditedEvent.Hash);
            var newInvite = chatInviteExportedConverterService
                .ToExportedChatInvite(domainEvent.AggregateEvent.ChatInviteEditedEvent,
                    domainEvent.AggregateEvent.ChatInviteEditedEvent.NewHash!);
            newInvite.Revoked = false;

            var exportedChatInvite = new TExportedChatInviteReplaced
            {
                Invite = invite,
                NewInvite = newInvite,
                Users = []
            };

            return SendRpcMessageToClientAsync(requestInfo, exportedChatInvite);
        }
        else
        {
            var invite = chatInviteExportedConverterService
                .ToExportedChatInvite(aggregateEvent, aggregateEvent.Hash);

            var exportedChatInvite = new TExportedChatInvite
            {
                Invite = invite,
                Users = []
            };

            return SendRpcMessageToClientAsync(requestInfo, exportedChatInvite);
        }
    }

    public async Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, MonoforumEnabledEvent> domainEvent, CancellationToken cancellationToken)
    {
        var e = domainEvent.AggregateEvent;
        channelAppService.InvalidateCache(e.ChannelId);
        if (e.RequestInfo.ReqMsgId != 0 && e.RequestInfo.AuthKeyId != 0)
        {
            var item = await GetChannelAndPhotoAsync(e.ChannelId);
            var channel = chatConverterService.ToChannel(e.RequestInfo, item.Item1, item.Item2, null, false);
            var updateChannel = new TUpdateChannel { ChannelId = e.ChannelId };
            var updates = new TUpdates
            {
                Updates = new TVector<IUpdate>(updateChannel),
                Users = [],
                Chats = [channel],
                Date = DateTime.UtcNow.ToTimestamp()
            };
            await SendRpcMessageToClientAsync(e.RequestInfo, updates);
        }

        await NotifyUpdateChannelAsync(e.RequestInfo with { ReqMsgId = 0 }, e.ChannelId);
    }

    public async Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelBoostLevelUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        var channelId = domainEvent.AggregateEvent.ChannelId;
        channelBoostLevelCache.SetLevel(channelId, domainEvent.AggregateEvent.Level);
        channelAppService.InvalidateCache(channelId);
        await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(channelId));
        var item = await GetChannelAndPhotoAsync(channelId);
        var updates = updatesConverterService.ToChannelUpdates(RequestInfo.Empty, item.Item1, item.Item2);
        await PushUpdatesToPeerAsync(new Peer(PeerType.Channel, channelId), updates);
    }

    public async Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelBoostsToUnblockRestrictionsUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        var channelId = domainEvent.AggregateEvent.ChannelId;
        channelAppService.InvalidateCache(channelId);
        await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(channelId));
        await NotifyUpdateChannelAsync(domainEvent.AggregateEvent.RequestInfo, channelId);
    }

    public async Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelEmojiStickersUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        var channelId = domainEvent.AggregateEvent.ChannelId;
        channelAppService.InvalidateCache(channelId);
        await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(channelId));
        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, new TBoolTrue());
        var item = await GetChannelAndPhotoAsync(channelId);
        var updates = updatesConverterService.ToChannelUpdates(RequestInfo.Empty, item.Item1, item.Item2);
        await PushUpdatesToPeerAsync(new Peer(PeerType.Channel, channelId), updates);
    }

    public async Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelSponsoredMessagesRestrictedEvent> domainEvent, CancellationToken cancellationToken)
    {
        var channelId = domainEvent.AggregateEvent.ChannelId;
        var requestInfo = domainEvent.AggregateEvent.RequestInfo;
        channelAppService.InvalidateCache(channelId);
        await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(channelId));
        await NotifyUpdateChannelAsync(requestInfo, channelId);
        if (requestInfo.UserId != 0 && requestInfo.PermAuthKeyId != 0)
        {
            var selfInvalidation = new TUpdates
            {
                Updates = new TVector<IUpdate>(new TUpdateChannel { ChannelId = channelId }),
                Users = [],
                Chats = [],
                Date = DateTime.UtcNow.ToTimestamp(),
                Seq = 0
            };
            await PushUpdatesToPeerAsync(new Peer(PeerType.User, requestInfo.UserId), selfInvalidation,
                excludeAuthKeyId: requestInfo.PermAuthKeyId);
        }
    }

    public async Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelLocationEditedEvent> domainEvent, CancellationToken cancellationToken)
    {
        var channelId = domainEvent.AggregateEvent.ChannelId;
        channelAppService.InvalidateCache(channelId);
        await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(channelId));
        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, new TBoolTrue());
        var item = await GetChannelAndPhotoAsync(channelId);
        var updates = updatesConverterService.ToChannelUpdates(RequestInfo.Empty, item.Item1, item.Item2);
        await PushUpdatesToPeerAsync(new Peer(PeerType.Channel, channelId), updates);
    }

    public async Task HandleAsync(IDomainEvent<ChannelAggregate, ChannelId, ChannelMainProfileTabUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        var channelId = domainEvent.AggregateEvent.ChannelId;
        channelAppService.InvalidateCache(channelId);
        await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(channelId));
        await SendRpcMessageToClientAsync(domainEvent.AggregateEvent.RequestInfo, new TBoolTrue());
        var item = await GetChannelAndPhotoAsync(channelId);
        var updates = updatesConverterService.ToChannelUpdates(RequestInfo.Empty, item.Item1, item.Item2);
        await PushUpdatesToPeerAsync(new Peer(PeerType.Channel, channelId), updates);
    }
}