using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.StarsSubscriptions;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

internal sealed class UpdatePaidMessagesPriceHandler(
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IRandomHelper randomHelper,
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IMessageAppService messageAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IChannelAppService channelAppService,
    IChatConverterService chatConverterService,
    IMongoDatabase mongoDatabase,
    IEventBus eventBus,
    IChannelInputResolver channelInputResolver,
    IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestUpdatePaidMessagesPrice, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestUpdatePaidMessagesPrice obj)
    {
        var channelPeer = await channelInputResolver.ResolveChannelPeerAsync(input, obj.Channel);
        await channelAdminRightsChecker.ThrowIfNotChannelOwnerAsync(channelPeer.PeerId, input.UserId);

        var channelReadModel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(channelPeer.PeerId));
        if (channelReadModel == null || !channelReadModel.Broadcast)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        }

        if (channelReadModel!.IsMonoforum)
        {
            RpcErrors.RpcErrors400.ChannelMonoforumUnsupported.ThrowRpcError();
        }

        var maxPaidStars = appConfigHelper?.GetInt64Value("stars_paid_message_amount_max", 10000) ?? 10000;
        if (obj.SendPaidMessagesStars < 0 || obj.SendPaidMessagesStars > maxPaidStars)
        {
            RpcErrors.RpcErrors400.StarsAmountInvalid.ThrowRpcError();
        }

        if (obj.SendPaidMessagesStars > 0 &&
            appConfigHelper != null &&
            !appConfigHelper.GetBoolValue("stars_paid_messages_available", true))
        {
            RpcErrors.RpcErrors400.StarsAmountInvalid.ThrowRpcError();
        }

        long? activeMonoforumId = channelReadModel.LinkedMonoforumId;
        var baseCreateChannelReq = input.ToRequestInfo() with { ReqMsgId = 0 };
        RequestInfo DetachedMonoforumReq() => StarsSubscriptionJoinUpdates.Detached(input.ToRequestInfo());

        if (obj.BroadcastMessagesAllowed && !channelReadModel.BroadcastMessagesAllowed)
        {
            // Reuse an existing monoforum linked to this broadcast channel if direct messages were
            // previously disabled and are now being re-enabled, preserving prior topic history.
            var existingMonoforumId = activeMonoforumId ?? await FindExistingMonoforumIdAsync(channelPeer.PeerId);
            long monoforumId;
            if (existingMonoforumId.HasValue)
            {
                monoforumId = existingMonoforumId.Value;
            }
            else
            {
                monoforumId = await idGenerator.NextLongIdAsync(IdType.ChannelId);
                var accessHash = randomHelper.NextInt64();
                var date = DateTime.UtcNow.ToTimestamp();
                var title = channelReadModel.Title;

                await commandBus.PublishAsync(new CreateChannelCommand(
                    ChannelId.Create(monoforumId),
                    baseCreateChannelReq with { RequestId = Guid.NewGuid() },
                    monoforumId, input.UserId, false, true, title, string.Empty,
                    null, null, accessHash, date, randomHelper.NextInt64(),
                    new TMessageActionChannelCreate { Title = title },
                    null, false, null, null, null));
            }

            await commandBus.PublishAsync(new EnableMonoforumCommand(
                ChannelId.Create(monoforumId),
                DetachedMonoforumReq(),
                monoforumId, isMonoforum: true, broadcastMessagesAllowed: false,
                linkedMonoforumId: channelPeer.PeerId,
                sendPaidMessagesStars: obj.SendPaidMessagesStars));

            await commandBus.PublishAsync(new EnableMonoforumCommand(
                ChannelId.Create(channelPeer.PeerId),
                DetachedMonoforumReq(),
                channelPeer.PeerId, isMonoforum: false, broadcastMessagesAllowed: true,
                linkedMonoforumId: monoforumId,
                sendPaidMessagesStars: obj.SendPaidMessagesStars));

            activeMonoforumId = monoforumId;
            await SendPaidMessagesPriceServiceMessageAsync(input, channelPeer.PeerId, broadcastMessagesAllowed: true, stars: obj.SendPaidMessagesStars);
        }
        else if (!obj.BroadcastMessagesAllowed && channelReadModel.BroadcastMessagesAllowed)
        {
            await commandBus.PublishAsync(new EnableMonoforumCommand(
                ChannelId.Create(channelPeer.PeerId),
                DetachedMonoforumReq(),
                channelPeer.PeerId, isMonoforum: false, broadcastMessagesAllowed: false,
                linkedMonoforumId: null,
                sendPaidMessagesStars: 0));

            if (channelReadModel.LinkedMonoforumId.HasValue)
            {
                await commandBus.PublishAsync(new EnableMonoforumCommand(
                    ChannelId.Create(channelReadModel.LinkedMonoforumId.Value),
                    DetachedMonoforumReq(),
                    channelReadModel.LinkedMonoforumId.Value, isMonoforum: true, broadcastMessagesAllowed: false,
                    linkedMonoforumId: channelPeer.PeerId,
                    sendPaidMessagesStars: 0));
            }

            activeMonoforumId = null;
            await SendPaidMessagesPriceServiceMessageAsync(input, channelPeer.PeerId, broadcastMessagesAllowed: false, stars: 0);
        }
        else if (obj.BroadcastMessagesAllowed && channelReadModel.BroadcastMessagesAllowed)
        {
            await commandBus.PublishAsync(new EnableMonoforumCommand(
                ChannelId.Create(channelPeer.PeerId),
                DetachedMonoforumReq(),
                channelPeer.PeerId, isMonoforum: false, broadcastMessagesAllowed: true,
                linkedMonoforumId: channelReadModel.LinkedMonoforumId,
                sendPaidMessagesStars: obj.SendPaidMessagesStars));

            if (channelReadModel.LinkedMonoforumId.HasValue)
            {
                await commandBus.PublishAsync(new EnableMonoforumCommand(
                    ChannelId.Create(channelReadModel.LinkedMonoforumId.Value),
                    DetachedMonoforumReq(),
                    channelReadModel.LinkedMonoforumId.Value, isMonoforum: true, broadcastMessagesAllowed: false,
                    linkedMonoforumId: channelPeer.PeerId,
                    sendPaidMessagesStars: obj.SendPaidMessagesStars));
            }

            await SendPaidMessagesPriceServiceMessageAsync(input, channelPeer.PeerId, broadcastMessagesAllowed: true, stars: obj.SendPaidMessagesStars);
        }

        // Drop local and remote cached copies of both the broadcast channel and monoforum so
        // CommandServer/QueryServer immediately see updated BroadcastMessagesAllowed/LinkedMonoforumId.
        var invalidatedMonoforumId = activeMonoforumId ?? channelReadModel.LinkedMonoforumId;
        channelAppService.InvalidateCache(channelPeer.PeerId);
        await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(channelPeer.PeerId));
        if (invalidatedMonoforumId.HasValue)
        {
            channelAppService.InvalidateCache(invalidatedMonoforumId.Value);
            await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(invalidatedMonoforumId.Value));
        }

        // Return a single authoritative TUpdates carrying both the updated broadcast channel and
        // its linked monoforum so clients immediately cache linked_monoforum_id and monoforum flags.
        var updates = new TVector<IUpdate> { new TUpdateChannel { ChannelId = channelPeer.PeerId } };
        var chats = new TVector<IChat>();

        var updatedBroadcast = await chatConverterService.GetChannelAsync(
            input, channelPeer.PeerId, checkChannelMember: true, channelMemberIsLeft: null, throwIfNotFound: false);
        if (updatedBroadcast != null)
        {
            chats.Add(updatedBroadcast);
        }

        if (activeMonoforumId.HasValue)
        {
            updates.Add(new TUpdateChannel { ChannelId = activeMonoforumId.Value });
            var monoforumChat = await chatConverterService.GetChannelAsync(
                input, activeMonoforumId.Value, checkChannelMember: true, channelMemberIsLeft: null, throwIfNotFound: false);
            if (monoforumChat != null)
            {
                chats.Add(monoforumChat);
            }
        }

        return new TUpdates
        {
            Updates = updates,
            Chats = chats,
            Users = new TVector<IUser>(),
            Date = DateTime.UtcNow.ToTimestamp(),
            Seq = 0
        };
    }

    private async Task<long?> FindExistingMonoforumIdAsync(long broadcastChannelId)
    {
        var col = mongoDatabase.GetCollection<BsonDocument>("eventflow-channelreadmodel");
        var filter = Builders<BsonDocument>.Filter.Eq("IsMonoforum", true) &
                     Builders<BsonDocument>.Filter.Eq("LinkedMonoforumId", broadcastChannelId);
        var doc = await col.Find(filter)
            .Project(Builders<BsonDocument>.Projection.Include("ChannelId"))
            .FirstOrDefaultAsync();
        if (doc != null && doc.TryGetValue("ChannelId", out var val) && !val.IsBsonNull)
        {
            return val.ToInt64();
        }

        return null;
    }

    private async Task SendPaidMessagesPriceServiceMessageAsync(
        IRequestInput input,
        long channelId,
        bool broadcastMessagesAllowed,
        long stars)
    {
        var sendInput = new SendMessageInput(
            input.ToRequestInfo() with { ReqMsgId = 0, RequestId = Guid.NewGuid() },
            senderUserId: input.UserId,
            toPeer: new Peer(PeerType.Channel, channelId),
            message: string.Empty,
            randomId: Random.Shared.NextInt64(),
            messageAction: new TMessageActionPaidMessagesPrice
            {
                BroadcastMessagesAllowed = broadcastMessagesAllowed,
                Stars = stars
            },
            sendMessageType: SendMessageType.MessageService
        );
        await messageAppService.SendMessageAsync([sendInput]);
    }
}
