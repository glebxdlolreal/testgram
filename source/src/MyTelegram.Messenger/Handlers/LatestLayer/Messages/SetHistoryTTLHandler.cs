using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Schema.Messages;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Set maximum Time-To-Live of all messages in the specified chat.
/// Possible errors
/// Code Type Description
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 TTL_PERIOD_INVALID The specified TTL period is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.setHistoryTTL"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SetHistoryTTLHandler(
    IAccessHashHelper2 accessHashHelper2,
    IFromMessagePeerResolver fromMessagePeerResolver,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IQueryProcessor queryProcessor,
    ICommandBus commandBus,
    IEventBus eventBus,
    IMongoDatabase mongoDatabase,
    IMessageAppService messageAppService,
    IObjectMessageSender objectMessageSender)
    : RpcResultObjectHandler<RequestSetHistoryTTL, IUpdates>
{
    private const int MaxTtlPeriodSeconds = 31536000;

    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestSetHistoryTTL obj)
    {
        var period = obj.Period;
        if (period < 0 || period > MaxTtlPeriodSeconds)
        {
            RpcErrors.RpcErrors400.TtlPeriodInvalid.ThrowRpcError();
        }

        Peer targetPeer;
        switch (obj.Peer)
        {
            case TInputPeerSelf:
                targetPeer = new Peer(PeerType.Self, input.UserId);
                break;

            case TInputPeerUser inputPeerUser:
                await accessHashHelper2.CheckAccessHashAsync(input, inputPeerUser);
                targetPeer = inputPeerUser.UserId == input.UserId
                    ? new Peer(PeerType.Self, input.UserId)
                    : new Peer(PeerType.User, inputPeerUser.UserId);
                break;

            case TInputPeerUserFromMessage userFromMessage:
                var resolvedUserId = await fromMessagePeerResolver.ResolveUserIdAsync(
                    input, userFromMessage.Peer, userFromMessage.MsgId, userFromMessage.UserId);
                targetPeer = resolvedUserId == input.UserId
                    ? new Peer(PeerType.Self, input.UserId)
                    : new Peer(PeerType.User, resolvedUserId);
                break;

            case TInputPeerChannel inputPeerChannel:
                await accessHashHelper2.CheckAccessHashAsync(input, inputPeerChannel);
                targetPeer = new Peer(PeerType.Channel, inputPeerChannel.ChannelId);
                break;

            case TInputPeerChannelFromMessage channelFromMessage:
                var resolvedChannelId = await fromMessagePeerResolver.ResolveChannelIdAsync(
                    input, channelFromMessage.Peer, channelFromMessage.MsgId, channelFromMessage.ChannelId);
                targetPeer = new Peer(PeerType.Channel, resolvedChannelId);
                break;

            case TInputPeerChat inputPeerChat:
                if (inputPeerChat.ChatId <= 0)
                {
                    RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
                }

                // Basic groups are supergroup-backed channels in Testgram.
                targetPeer = new Peer(PeerType.Channel, inputPeerChat.ChatId);
                break;

            default:
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                return null!;
        }

        var requestInfo = input.ToRequestInfo();
        var now = CurrentDate;

        if (targetPeer.PeerType == PeerType.Channel)
        {
            var channelId = targetPeer.PeerId;
            var channelReadModel = await channelAppService.GetAsync((long?)channelId);
            if (channelReadModel == null || channelReadModel.IsDeleted)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                return null!;
            }

            await channelAdminRightsChecker.CheckAdminRightAsync(
                channelId,
                input.UserId,
                r => r.DeleteMessages,
                RpcErrors.RpcErrors403.ChatAdminRequired);

            var channelFull = await channelAppService.GetChannelFullAsync(channelId);
            var currentTtl = channelFull?.TtlPeriod ?? channelReadModel.TtlPeriod ?? 0;
            if (currentTtl == period)
            {
                RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
            }

            await commandBus.PublishAsync(new SetChannelTtlPeriodCommand(
                ChannelId.Create(channelId),
                requestInfo,
                period));

            channelAppService.InvalidateCache(channelId);
            await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(channelId));

            await AdminLogHelper.LogChangeHistoryTTL(mongoDatabase, channelId, input.UserId, currentTtl, period);

            var action = new TMessageActionSetMessagesTTL
            {
                Period = period,
                AutoSettingFrom = null
            };
            var sendInput = new SendMessageInput(
                requestInfo with { ReqMsgId = 0 },
                input.UserId,
                targetPeer,
                string.Empty,
                Random.Shared.NextInt64(),
                sendMessageType: SendMessageType.MessageService,
                messageType: MessageType.Text,
                messageAction: action);
            await messageAppService.SendMessageAsync([sendInput]);

            var updateObj = new TUpdatePeerHistoryTTL
            {
                Peer = new TPeerChannel { ChannelId = channelId },
                TtlPeriod = period > 0 ? period : null
            };
            var updates = new TUpdates
            {
                Updates = new TVector<IUpdate>(updateObj),
                Users = new TVector<IUser>(),
                Chats = new TVector<IChat>(),
                Date = now,
                Seq = 0
            };

            await objectMessageSender.PushMessageToPeerAsync(
                new Peer(PeerType.User, input.UserId),
                updates,
                excludeAuthKeyId: input.PermAuthKeyId);
            await objectMessageSender.PushMessageToPeerAsync(
                new Peer(PeerType.Channel, channelId),
                updates,
                excludeUserId: input.UserId);

            return updates;
        }
        else
        {
            var callerDialogId = DialogId.Create(input.UserId, targetPeer);
            var callerDialog = await queryProcessor.ProcessAsync(new GetDialogByIdQuery(callerDialogId.Value));
            var currentTtl = callerDialog?.TtlPeriod ?? 0;
            if (callerDialog != null && currentTtl == period)
            {
                RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
            }

            // Update caller's dialog via EventFlow.
            await commandBus.PublishAsync(new SetDialogTtlPeriodCommand(
                callerDialogId,
                requestInfo with { RequestId = Guid.NewGuid() },
                input.UserId,
                targetPeer,
                period));

            // In 1:1 chats, update the other participant's dialog as well so both sides stay in sync.
            if (targetPeer.PeerType == PeerType.User && targetPeer.PeerId != input.UserId)
            {
                var otherDialogId = DialogId.Create(targetPeer.PeerId, PeerType.User, input.UserId);
                await commandBus.PublishAsync(new SetDialogTtlPeriodCommand(
                    otherDialogId,
                    requestInfo with { RequestId = Guid.NewGuid() },
                    targetPeer.PeerId,
                    new Peer(PeerType.User, input.UserId),
                    period));
            }

            var action = new TMessageActionSetMessagesTTL
            {
                Period = period,
                AutoSettingFrom = null
            };
            var sendInput = new SendMessageInput(
                requestInfo with { ReqMsgId = 0 },
                input.UserId,
                targetPeer,
                string.Empty,
                Random.Shared.NextInt64(),
                sendMessageType: SendMessageType.MessageService,
                messageType: MessageType.Text,
                messageAction: action);
            await messageAppService.SendMessageAsync([sendInput]);

            var callerUpdate = new TUpdatePeerHistoryTTL
            {
                Peer = new TPeerUser { UserId = targetPeer.PeerId },
                TtlPeriod = period > 0 ? period : null
            };
            var callerUpdates = new TUpdates
            {
                Updates = new TVector<IUpdate>(callerUpdate),
                Users = new TVector<IUser>(),
                Chats = new TVector<IChat>(),
                Date = now,
                Seq = 0
            };

            // Push to caller's other sessions.
            await objectMessageSender.PushMessageToPeerAsync(
                new Peer(PeerType.User, input.UserId),
                callerUpdates,
                excludeAuthKeyId: input.PermAuthKeyId);

            // Push to the other participant in a 1:1 chat.
            if (targetPeer.PeerType == PeerType.User && targetPeer.PeerId != input.UserId)
            {
                var otherUpdates = new TUpdates
                {
                    Updates = new TVector<IUpdate>(new TUpdatePeerHistoryTTL
                    {
                        Peer = new TPeerUser { UserId = input.UserId },
                        TtlPeriod = period > 0 ? period : null
                    }),
                    Users = new TVector<IUser>(),
                    Chats = new TVector<IChat>(),
                    Date = now,
                    Seq = 0
                };
                await objectMessageSender.PushMessageToPeerAsync(
                    new Peer(PeerType.User, targetPeer.PeerId),
                    otherUpdates);
            }

            return callerUpdates;
        }
    }
}
