using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Send one or more chosen peers, as requested by a <a href="https://corefork.telegram.org/constructor/keyboardButtonRequestPeer">keyboardButtonRequestPeer</a> button
/// (either from a reply keyboard message or from a Mini App via <a href="https://corefork.telegram.org/api/web-events#web-app-request-chat">web_app_request_chat</a>).
/// Possible errors
/// Code Type Description
/// 400 MESSAGE_ID_INVALID The provided message id is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 WEBAPP_REQ_ID_INVALID The specified webapp_req_id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.sendBotRequestedPeer"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SendBotRequestedPeerHandler(
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IMongoDatabase mongoDatabase,
    IBotRequestedButtonStore requestedButtonStore,
    IEventBus eventBus) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSendBotRequestedPeer, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestSendBotRequestedPeer obj)
    {
        await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        var botPeer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (botPeer is not { PeerType: PeerType.User })
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var bot = await queryProcessor.ProcessAsync(new GetUserByIdQuery(botPeer!.PeerId));
        if (bot is not { Bot: true } || bot.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var hasWebappReqId = !string.IsNullOrWhiteSpace(obj.WebappReqId);
        var hasMsgId = obj.MsgId is > 0;
        if (hasWebappReqId == hasMsgId)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        if (obj.RequestedPeers == null || obj.RequestedPeers.Count == 0)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var chosen = new List<Peer>(obj.RequestedPeers!.Count);
        foreach (var requestedPeer in obj.RequestedPeers)
        {
            await accessHashHelper.CheckAccessHashAsync(input, requestedPeer);
            var peer = peerHelper.GetPeer(requestedPeer, input.UserId);
            if (peer?.PeerType is not (PeerType.User or PeerType.Self or PeerType.Chat or PeerType.Channel))
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            chosen.Add(peer!.PeerType == PeerType.Self ? new Peer(PeerType.User, peer.PeerId) : peer);
        }

        bool isManagedBotCreated = false;
        bool nameRequested = false;
        bool usernameRequested = false;
        bool photoRequested = false;
        int? replyToMsgId = null;

        if (hasWebappReqId)
        {
            var stored = await requestedButtonStore.GetAsync(botPeer.PeerId, input.UserId, obj.WebappReqId!);
            if (stored == null)
            {
                WebEventsExtraRpcErrors.WebappReqIdInvalid.ThrowRpcError();
            }

            if (stored!.ButtonId != obj.ButtonId)
            {
                RpcErrors.RpcErrors400.ButtonIdInvalid.ThrowRpcError();
            }

            if (chosen.Count > stored.MaxQuantity)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            await ValidateChosenPeersAsync(input.UserId, botPeer.PeerId, stored.PeerType, chosen);

            // Consume only after all validations pass so a fixable retry isn't destroyed.
            var consumed = await requestedButtonStore.ConsumeAsync(botPeer.PeerId, input.UserId, obj.WebappReqId!);
            if (consumed == null)
            {
                WebEventsExtraRpcErrors.WebappReqIdInvalid.ThrowRpcError();
            }

            if (botPeer.PeerId == MyTelegramConsts.BotFatherUserId && consumed!.AccessBotId is long target)
            {
                if (obj.RequestedPeers.Any(p => p is not (TInputPeerUser or TInputPeerSelf)) ||
                    chosen.Any(p => p.PeerType != PeerType.User)) RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                var allowed = chosen.Select(p => p.PeerId).Where(id => id != input.UserId).Distinct().ToList();
                var updated = await mongoDatabase.GetCollection<BsonDocument>("botfather-bot-state").UpdateOneAsync(
                    new BsonDocument { ["BotUserId"] = target, ["OwnerId"] = input.UserId, ["AccessRestricted"] = true,
                        ["AccessRequest"] = consumed.WebappReqId },
                    Builders<BsonDocument>.Update.Set("AccessUsers", allowed).Unset("AccessRequest"));
                if (updated.MatchedCount != 1) WebEventsExtraRpcErrors.WebappReqIdInvalid.ThrowRpcError();
                // BotFather consumes the selection itself. No service message discloses the chosen users.
                return new TUpdates { Date = CurrentDate, Seq = 0, Users = [], Chats = [], Updates = [] };
            }

            isManagedBotCreated = stored.PeerType is TRequestPeerTypeCreateBot;
            nameRequested = stored.NameRequested;
            usernameRequested = stored.UsernameRequested;
            photoRequested = stored.PhotoRequested;
        }
        else
        {
            replyToMsgId = obj.MsgId!.Value;
            // Inspect the source message's reply keyboard when present so requestPeerTypeCreateBot
            // and name/username/photo flags on keyboard buttons are honored identically.
            var msg = await queryProcessor.ProcessAsync(
                new GetMessageByIdQuery(MessageId.Create(input.UserId, replyToMsgId.Value).Value));
            var markup = msg?.ReplyMarkup2;
            if (markup == null && msg?.ReplyMarkup is { Length: > 0 } markupBytes)
            {
                var buffer = new ReadOnlyMemory<byte>(markupBytes);
                markup = buffer.Read<IReplyMarkup>();
            }

            var matchingButton = FindRequestPeerButton(markup, obj.ButtonId);
            if (matchingButton is { } btn)
            {
                if (chosen.Count > Math.Max(1, btn.MaxQuantity))
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                await ValidateChosenPeersAsync(input.UserId, botPeer.PeerId, btn.PeerType, chosen);
                isManagedBotCreated = btn.PeerType is TRequestPeerTypeCreateBot;
                nameRequested = btn.NameRequested;
                usernameRequested = btn.UsernameRequested;
                photoRequested = btn.PhotoRequested;
            }
        }

        // The service message (and an in-process bot's answer) is sent by the command server: this
        // request is answered by the query server, whose message ids would collide.
        await eventBus.PublishAsync(new BotRequestedPeerEvent(
            input.UserId,
            input.PermAuthKeyId,
            input.Layer,
            botPeer.PeerId,
            replyToMsgId,
            obj.ButtonId,
            chosen,
            IsManagedBotCreated: isManagedBotCreated,
            NameRequested: nameRequested,
            UsernameRequested: usernameRequested,
            PhotoRequested: photoRequested));

        return new TUpdates
        {
            Updates = new TVector<IUpdate>(),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = CurrentDate,
            Seq = 0
        };
    }

    private async Task ValidateChosenPeersAsync(long userId, long managerBotId, IRequestPeerType? peerType, IReadOnlyList<Peer> chosen)
    {
        if (peerType == null)
        {
            return;
        }

        switch (peerType)
        {
            case TRequestPeerTypeCreateBot create:
            {
                if (chosen.Count != 1 || chosen[0].PeerType != PeerType.User)
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                var createdBot = await userAppService.GetAsync((long?)chosen[0].PeerId);
                if (createdBot is not { Bot: true } || createdBot.IsDeleted == true)
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                var botState = await mongoDatabase.GetCollection<BsonDocument>("botfather-bot-state")
                    .Find(Builders<BsonDocument>.Filter.Eq("BotUserId", chosen[0].PeerId))
                    .FirstOrDefaultAsync();
                var ownerId = botState != null && botState.TryGetValue("OwnerId", out var oid) ? oid.ToInt64() : 0;
                var storedManager = botState != null && botState.TryGetValue("ManagerBotId", out var mid) && !mid.IsBsonNull
                    ? mid.ToInt64()
                    : 0;
                if (!create.BotManaged || ownerId != userId || storedManager != managerBotId)
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }
                break;
            }

            case TRequestPeerTypeUser userReq:
            {
                var ids = chosen.Select(p =>
                {
                    if (p.PeerType != PeerType.User) RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                    return p.PeerId;
                }).Distinct().ToList();
                var users = (await userAppService.GetListAsync(ids)).ToDictionary(u => u.UserId);
                foreach (var id in ids)
                {
                    if (!users.TryGetValue(id, out var u) || u.IsDeleted == true)
                    {
                        RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                    }

                    if (userReq.Bot.HasValue && u!.Bot != userReq.Bot.Value)
                    {
                        RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                    }

                    if (userReq.Premium.HasValue && u!.Premium != userReq.Premium.Value)
                    {
                        RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                    }
                }
                break;
            }

            case TRequestPeerTypeChat chatReq:
            {
                if (chosen.Count != 1)
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                var p = chosen[0];
                if (p.PeerType == PeerType.Channel)
                {
                    var ch = await channelAppService.GetAsync((long?)p.PeerId);
                    if (ch == null || ch.Broadcast)
                    {
                        RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                    }

                    if (chatReq.Creator && ch!.CreatorId != userId)
                    {
                        RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                    }

                    if (chatReq.Forum.HasValue && ch!.Forum != chatReq.Forum.Value)
                    {
                        RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                    }

                    if (chatReq.HasUsername.HasValue && !string.IsNullOrEmpty(ch!.UserName) != chatReq.HasUsername.Value)
                    {
                        RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                    }
                }
                else if (p.PeerType == PeerType.Chat)
                {
                    var chat = await queryProcessor.ProcessAsync(new GetChatByChatIdQuery(p.PeerId));
                    if (chat == null)
                    {
                        RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                    }

                    if (chatReq.Forum == true || chatReq.HasUsername == true)
                    {
                        RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                    }
                }
                else
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }
                break;
            }

            case TRequestPeerTypeBroadcast broadcastReq:
            {
                if (chosen.Count != 1 || chosen[0].PeerType != PeerType.Channel)
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                var ch = await channelAppService.GetAsync((long?)chosen[0].PeerId);
                if (ch == null || !ch.Broadcast)
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                if (broadcastReq.Creator && ch!.CreatorId != userId)
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                if (broadcastReq.HasUsername.HasValue && !string.IsNullOrEmpty(ch!.UserName) != broadcastReq.HasUsername.Value)
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }
                break;
            }
        }
    }

    private static (IRequestPeerType PeerType, int MaxQuantity, bool NameRequested, bool UsernameRequested, bool PhotoRequested)?
        FindRequestPeerButton(IReplyMarkup? markup, int buttonId)
    {
        if (markup is not TReplyKeyboardMarkup { Rows: { } rows })
        {
            return null;
        }

        foreach (var row in rows.OfType<TKeyboardButtonRow>())
        {
            foreach (var btn in row.Buttons ?? [])
            {
                if (btn is not TKeyboardButton kbBtn)
                {
                    continue;
                }

                if (kbBtn.Type is TInputButtonTypeRequestPeer inp && inp.ButtonId == buttonId)
                {
                    return (inp.PeerType, inp.MaxQuantity, inp.NameRequested, inp.UsernameRequested, inp.PhotoRequested);
                }

                if (kbBtn.Type is TButtonTypeRequestPeer req && req.ButtonId == buttonId)
                {
                    return (req.PeerType, req.MaxQuantity, false, false, false);
                }
            }
        }

        return null;
    }
}
