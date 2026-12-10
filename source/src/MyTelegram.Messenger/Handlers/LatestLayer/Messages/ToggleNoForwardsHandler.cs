using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Enable or disable <a href="https://telegram.org/blog/protected-content-delete-by-date-and-more">content protection</a> on a channel or chat
/// Possible errors
/// Code Type Description
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.toggleNoForwards"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ToggleNoForwardsHandler(
    ICommandBus commandBus,
    IPeerHelper peerHelper,
    IMessageAppService messageAppService,
    IMongoDatabase mongoDatabase,
    IPrivateChatNoForwardsService privateChatNoForwardsService,
    IAccessHashHelper2 accessHashHelper,
    IChannelAppService channelAppService,
    IUserAppService userAppService,
    IQueryProcessor queryProcessor,
    IRandomHelper randomHelper,
    IAppConfigHelper? appConfigHelper = null) : RpcResultObjectHandler<RequestToggleNoForwards, IUpdates>
{
    private static readonly RpcError RequestMsgExpired = new(400, "REQUEST_MSG_EXPIRED");

    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestToggleNoForwards obj)
    {
        if (peerHelper.IsBotUser(input.UserId))
        {
            RpcErrors.RpcErrors400.BotMethodInvalid.ThrowRpcError();
        }

        switch (obj.Peer)
        {
            case TInputPeerChannel inputPeerChannel:
            {
                await accessHashHelper.CheckAccessHashAsync(input, inputPeerChannel);
                var channelReadModel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(inputPeerChannel.ChannelId));
                if (channelReadModel == null)
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                var command = new ToggleChannelNoForwardsCommand(
                    ChannelId.Create(inputPeerChannel.ChannelId),
                    input.ToRequestInfo(),
                    obj.Enabled);
                await commandBus.PublishAsync(command);
                channelAppService.InvalidateCache(inputPeerChannel.ChannelId);
                await AdminLogHelper.LogToggleNoForwards(mongoDatabase, inputPeerChannel.ChannelId, input.UserId, obj.Enabled);
                return null!;
            }
            case TInputPeerChat inputPeerChat:
            {
                var chatReadModel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(inputPeerChat.ChatId));
                if (chatReadModel == null)
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                var command = new ToggleChannelNoForwardsCommand(
                    ChannelId.Create(inputPeerChat.ChatId),
                    input.ToRequestInfo(),
                    obj.Enabled);
                await commandBus.PublishAsync(command);
                channelAppService.InvalidateCache(inputPeerChat.ChatId);
                await AdminLogHelper.LogToggleNoForwards(mongoDatabase, inputPeerChat.ChatId, input.UserId, obj.Enabled);
                return null!;
            }
            case TInputPeerUser inputPeerUser:
                return await TogglePrivateChatNoForwardsAsync(input, inputPeerUser, obj.Enabled, obj.RequestMsgId);
        }

        RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        return null!;
    }

    private async Task<IUpdates> TogglePrivateChatNoForwardsAsync(
        IRequestInput input,
        TInputPeerUser inputPeerUser,
        bool enabled,
        int? requestMsgId)
    {
        await accessHashHelper.CheckAccessHashAsync(input, inputPeerUser);
        var peer = peerHelper.GetPeer(inputPeerUser, input.UserId);
        if (peer.PeerId == input.UserId)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var targetUser = await queryProcessor.ProcessAsync(new GetUserByIdQuery(peer.PeerId));
        if (targetUser == null)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (targetUser!.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.InputUserDeactivated.ThrowRpcError();
        }

        if (targetUser.Bot ||
            targetUser.Support ||
            peerHelper.IsBotUser(targetUser.UserId) ||
            PeerKindHelper.IsSystemUserId(targetUser.UserId) ||
            MyTelegramConsts.IsReservedSystemBotUserId(targetUser.UserId))
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var caller = await queryProcessor.ProcessAsync(new GetUserByIdQuery(input.UserId));
        if (caller?.Bot == true)
        {
            RpcErrors.RpcErrors400.BotMethodInvalid.ThrowRpcError();
        }

        var state = await privateChatNoForwardsService.GetStateAsync(input.UserId, peer.PeerId);

        if (requestMsgId.HasValue)
        {
            var reqId = requestMsgId.Value;
            var msg = await queryProcessor.ProcessAsync(new GetMessageByIdQuery(MessageId.Create(input.UserId, reqId).Value));
            if (msg == null ||
                msg.ToPeerType != PeerType.User ||
                msg.ToPeerId != peer.PeerId ||
                msg.Out ||
                msg.SendMessageType != SendMessageType.MessageService ||
                msg.MessageAction is not TMessageActionNoForwardsRequest reqAction)
            {
                RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
                return null!;
            }

            var noForwardsExpirePeriod = appConfigHelper?.GetInt32Value(
                "no_forwards_request_expire_period",
                MyTelegramConsts.NoForwardsRequestExpirePeriod) ?? MyTelegramConsts.NoForwardsRequestExpirePeriod;
            if (reqAction.Expired ||
                CurrentDate >= msg.Date + noForwardsExpirePeriod ||
                (state.Enabled && state.EnabledByUserId == peer.PeerId))
            {
                RequestMsgExpired.ThrowRpcError();
            }

            if (enabled && !state.Enabled && caller?.Premium != true)
            {
                RpcErrors.RpcErrors403.PremiumAccountRequired.ThrowRpcError();
            }

            if (!await privateChatNoForwardsService.TryClaimRequestAsync(input.UserId, reqId, CurrentDate))
            {
                RequestMsgExpired.ThrowRpcError();
            }

            var expireRequestInfo = input.ToRequestInfo() with { ReqMsgId = 0 };
            await commandBus.PublishAsync(new ExpireNoForwardsRequestCommand(
                MessageId.Create(input.UserId, reqId),
                expireRequestInfo));
            if (msg.SenderMessageId > 0)
            {
                await commandBus.PublishAsync(new ExpireNoForwardsRequestCommand(
                    MessageId.Create(peer.PeerId, msg.SenderMessageId),
                    expireRequestInfo));
            }

            await privateChatNoForwardsService.SetEnabledAsync(input.UserId, peer.PeerId, enabled, CurrentDate);

            var replyToggleInput = new SendMessageInput(
                input.ToRequestInfo(),
                input.UserId,
                peer,
                string.Empty,
                randomHelper.NextInt64(),
                inputReplyTo: new TInputReplyToMessage { ReplyToMsgId = reqId },
                sendMessageType: SendMessageType.MessageService,
                messageType: MessageType.Text,
                messageAction: new TMessageActionNoForwardsToggle
                {
                    PrevValue = state.Enabled,
                    NewValue = enabled
                });
            await messageAppService.SendMessageAsync([replyToggleInput]);

            return null!;
        }

        if (enabled)
        {
            if (!state.Enabled)
            {
                if (caller?.Premium != true)
                {
                    RpcErrors.RpcErrors403.PremiumAccountRequired.ThrowRpcError();
                }

                await privateChatNoForwardsService.SetEnabledAsync(input.UserId, peer.PeerId, true, CurrentDate);
                await SendServiceMessageAsync(
                    input,
                    peer,
                    new TMessageActionNoForwardsToggle
                    {
                        PrevValue = false,
                        NewValue = true
                    });
                return null!;
            }

            if (state.EnabledByUserId != input.UserId && caller?.Premium != true)
            {
                RpcErrors.RpcErrors403.PremiumAccountRequired.ThrowRpcError();
            }

            return EmptyUpdates();
        }

        if (!state.Enabled)
        {
            return EmptyUpdates();
        }

        if (state.EnabledByUserId == input.UserId)
        {
            await privateChatNoForwardsService.SetEnabledAsync(input.UserId, peer.PeerId, false, CurrentDate);
            await SendServiceMessageAsync(
                input,
                peer,
                new TMessageActionNoForwardsToggle
                {
                    PrevValue = true,
                    NewValue = false
                });
            return null!;
        }

        await SendServiceMessageAsync(
            input,
            peer,
            new TMessageActionNoForwardsRequest
            {
                Expired = false,
                PrevValue = true,
                NewValue = false
            });
        return null!;
    }

    private Task SendServiceMessageAsync(IRequestInput input, Peer peer, IMessageAction action)
    {
        var sendInput = new SendMessageInput(
            input.ToRequestInfo(),
            input.UserId,
            peer,
            string.Empty,
            randomHelper.NextInt64(),
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: action);
        return messageAppService.SendMessageAsync([sendInput]);
    }

    private TUpdates EmptyUpdates() => new()
    {
        Updates = new TVector<IUpdate>(),
        Users = new TVector<IUser>(),
        Chats = new TVector<IChat>(),
        Date = CurrentDate,
        Seq = 0
    };
}
