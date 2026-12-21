using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Phone;
using MyTelegram.Messenger.Services.Premium;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Press an inline callback button and get a callback answer from the bot.
/// See https://corefork.telegram.org/method/messages.getBotCallbackAnswer
/// </summary>
internal sealed class GetBotCallbackAnswerHandler(
    IBotFatherBotService botFatherBotService,
    IEventBus eventBus,
    IPeerHelper peerHelper,
    IMongoDatabase database,
    IMessageAppService messageAppService,
    IQueryProcessor queryProcessor,
    IBotUpdatesSender botUpdatesSender,
    MyTelegram.Messenger.Services.Business.IBusinessConnectionStore businessConnectionStore,
    IMessageConverterService messageConverterService,
    IAiMessageAccess messageAccess,
    IInlineBotMessageStore inlineMessages,
    IChannelAppService channels,
    IOptions<MyTelegramMessengerServerOptions> options,
    ILogger<GetBotCallbackAnswerHandler> logger) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetBotCallbackAnswer, MyTelegram.Schema.Messages.IBotCallbackAnswer>
{
    private const string PendingCollection = "pending_callback_queries";

    protected override async Task<MyTelegram.Schema.Messages.IBotCallbackAnswer> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestGetBotCallbackAnswer obj)
    {
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);

        if (obj.Data.HasValue)
        {
            var data = System.Text.Encoding.UTF8.GetString(obj.Data.Value.Span);

            // Handle channel transfer rejection
            if (data.StartsWith("reject_channel_transfer:"))
            {
                await HandleRejectChannelTransferAsync(input, data);
                return new MyTelegram.Schema.Messages.TBotCallbackAnswer
                {
                    CacheTime = 0,
                    Message = "Channel transfer rejected successfully"
                };
            }

            // Handle BotFather bot callbacks
            if (peer.PeerId == BotFatherBotService.BotUserId)
            {
                // Buttons marked requires_password (transferring a bot) are refused here, before any
                // work starts, so the client can show the password error.
                await botFatherBotService.CheckCallbackPasswordAsync(input, data, obj.Password);
                _ = Task.Run(() => botFatherBotService.HandleCallbackAsync(input, input.UserId, obj.MsgId, data));
                return new MyTelegram.Schema.Messages.TBotCallbackAnswer { CacheTime = 0 };
            }

            // @PremiumBot's term switch answers with a new invoice, not with a toast.
            if (peer.PeerId == PremiumBotService.BotUserId)
            {
                // Answered by the command server: it is the one process that allocates message ids.
                await eventBus.PublishAsync(new PremiumBotCallbackRequestedEvent(input.UserId, input.PermAuthKeyId,
                    input.Layer, data));
                return new MyTelegram.Schema.Messages.TBotCallbackAnswer { CacheTime = 0, NativeUi = true };
            }
        }

        var (_, rows) = await messageAccess.ReadAsync(input, obj.Peer, [obj.MsgId]);
        var pressed = rows.Single();
        if (peer.PeerType == PeerType.Channel && !await CanReadHistoryAsync(input.UserId, peer, obj.MsgId))
            RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
        if (pressed.ViaBusinessBotId is { } businessBotId)
            return await ForwardToBusinessBotAsync(input, obj, peer, pressed, businessBotId);

        var botId = pressed.ViaBotId ?? pressed.SenderUserId;
        if (await queryProcessor.ProcessAsync(new GetUserByIdQuery(botId)) is not { Bot: true, IsDeleted: not true })
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();

        await BotCommunication.CheckAccessAsync(database, botId, input.UserId);
        return await ForwardCallbackToBotAsync(input, obj, peer, pressed, botId);
    }

    private async Task<MyTelegram.Schema.Messages.IBotCallbackAnswer> ForwardToBusinessBotAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetBotCallbackAnswer obj,
        Peer peer, IMessageReadModel pressed, long botId)
    {
        var ownerUserId = pressed.SenderUserId;
        if (peer.PeerType != PeerType.User || (ownerUserId != input.UserId && ownerUserId != peer.PeerId))
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        var connection = await businessConnectionStore.GetByUserAsync(ownerUserId);
        if (connection == null || connection.UserId != ownerUserId || connection.BotId != botId)
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        var ownerCopy = await ResolveSourceAsync(pressed, peer, input.UserId);

        var queryId = Random.Shared.NextInt64();
        var update = new TUpdateBusinessBotCallbackQuery
        {
            QueryId = queryId,
            UserId = input.UserId,
            ConnectionId = connection!.ConnectionId,
            Message = messageConverterService.ToMessage(ownerUserId, ownerCopy),
            ChatInstance = HashCode.Combine(peer.PeerId, input.UserId),
            Data = obj.Data
        };
        return await SendCallbackAsync(botUpdatesSender, logger, input.UserId, peer, obj.MsgId, botId, queryId, update);
    }

    /// <summary>
    /// Pushes updateBotCallbackQuery (or the inline variant) to the bot and waits for its
    /// messages.setBotCallbackAnswer reply.
    /// </summary>
    private async Task<MyTelegram.Schema.Messages.IBotCallbackAnswer> ForwardCallbackToBotAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetBotCallbackAnswer obj,
        Peer peer,
        IMessageReadModel pressed,
        long botId)
    {
        var queryId = Random.Shared.NextInt64();

        // chat_instance identifies the chat the button lives in; it must stay stable per chat+user
        // so bots can group presses coming from the same conversation.
        var chatInstance = HashCode.Combine(peer.PeerId, input.UserId);

        var source = await ResolveSourceAsync(pressed, peer, input.UserId);
        var useInline = pressed.ViaBotId.HasValue || await UseInlineAsync(botId, peer, source);
        var botPeer = peer.PeerType == PeerType.User ? new Peer(PeerType.User, input.UserId) : peer;
        IUpdate update = useInline ? new TUpdateInlineBotCallbackQuery
        {
            QueryId = queryId,
            UserId = input.UserId,
            MsgId = await inlineMessages.GetCallbackIdAsync(botId, source, options.Value.ThisDcId),
            ChatInstance = chatInstance,
            Data = obj.Data
        } : new TUpdateBotCallbackQuery
        {
            QueryId = queryId,
            UserId = input.UserId,
            Peer = GroupCallStateHelper.ToPeer(botPeer.PeerType, botPeer.PeerId),
            MsgId = source.MessageId,
            ChatInstance = chatInstance,
            Data = obj.Data
        };

        return await SendCallbackAsync(botUpdatesSender, logger, input.UserId, peer, obj.MsgId, botId, queryId, update);
    }

    internal static async Task<MyTelegram.Schema.Messages.IBotCallbackAnswer> SendCallbackAsync(
        IBotUpdatesSender botUpdatesSender, ILogger logger,
        long userId, Peer peer, int messageId, long botId, long queryId, IUpdate update)
    {
        var extraFields = new BsonDocument
        {
            ["ephemeral"] = update is TUpdateEphemeralBotCallbackQuery,
            ["user_id"] = userId,
            ["peer_id"] = peer.PeerId,
            ["msg_id"] = messageId,
            ["alert"] = false,
            ["message"] = string.Empty,
            ["url"] = string.Empty,
            ["cache_time"] = 0
        };

        var result = await botUpdatesSender.SendQueryAndWaitAsync(
            PendingCollection, queryId, botId, update, extraFields);

        if (!result.Success || result.Document == null)
        {
            logger.LogWarning("Bot did not answer callback query: botId={BotId} queryId={QueryId}", botId, queryId);
            throw new RpcException(new RpcError(400,
                result.Error ?? RpcErrors.RpcErrors400.BotResponseTimeout.Message));
        }

        var doc = result.Document;
        var message = GetString(doc, "message");
        var url = GetString(doc, "url");

        return new MyTelegram.Schema.Messages.TBotCallbackAnswer
        {
            Alert = doc.TryGetValue("alert", out var alertValue) && alertValue.IsBoolean && alertValue.AsBoolean,
            Message = string.IsNullOrEmpty(message) ? null : message,
            Url = string.IsNullOrEmpty(url) ? null : url,
            HasUrl = !string.IsNullOrEmpty(url),
            CacheTime = GetInt32(doc, "cache_time")
        };
    }

    private async Task<bool> CanReadHistoryAsync(long userId, Peer peer, int msgId)
    {
        var dialog = await queryProcessor.ProcessAsync(new GetDialogByIdQuery(DialogId.Create(userId, peer).Value));
        return msgId > (dialog?.ChannelHistoryMinId ?? 0);
    }

    private async Task<bool> UseInlineAsync(long botId, Peer peer, IMessageReadModel source)
    {
        var state = await database.GetCollection<BsonDocument>("botfather-bot-state")
            .Find(new BsonDocument("BotUserId", botId)).Project(Builders<BsonDocument>.Projection.Include("InlineCallbackMode"))
            .FirstOrDefaultAsync();
        var mode = state == null ? "" : GetString(state, "InlineCallbackMode");
        if (mode != "auto" || peer.PeerType is not (PeerType.Channel or PeerType.Chat)) return mode == "inline";
        var channel = await channels.GetAsync((long?)peer.PeerId);
        return channel == null || !await channels.HasReadAccessAsync(botId, channel) ||
            !await CanReadHistoryAsync(botId, peer, source.MessageId);
    }

    private async Task<IMessageReadModel> ResolveSourceAsync(IMessageReadModel pressed, Peer peer, long userId)
    {
        // A private inbox has its own numbering. Only the original sender's copy can be edited.
        var source = pressed;
        if (peer.PeerType != PeerType.Channel && pressed.SenderUserId != userId)
        {
            if (pressed.SenderMessageId <= 0) RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
            source = await queryProcessor.ProcessAsync(new GetMessageByIdQuery(
                MessageId.Create(pressed.SenderUserId, pressed.SenderMessageId).Value));
            var destination = peer.PeerType == PeerType.User ? userId : peer.PeerId;
            if (source == null || source.OwnerPeerId != pressed.SenderUserId || source.SenderUserId != pressed.SenderUserId ||
                source.MessageId != pressed.SenderMessageId || source.ToPeerId != destination || source.ToPeerType != peer.PeerType ||
                source.ViaBotId != pressed.ViaBotId || source.ViaBusinessBotId != pressed.ViaBusinessBotId || source.IsQuickReplyMessage)
                RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }
        if ((source!.ReplyMarkup2 ?? source.ReplyMarkup.ToTObject<IReplyMarkup>()) is not TReplyInlineMarkup)
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        return source!;
    }

    private static string GetString(BsonDocument doc, string name)
    {
        return doc.TryGetValue(name, out var value) && value.IsString ? value.AsString : string.Empty;
    }

    private static int GetInt32(BsonDocument doc, string name)
    {
        if (!doc.TryGetValue(name, out var value))
        {
            return 0;
        }

        return value.BsonType switch
        {
            BsonType.Int32 => value.AsInt32,
            BsonType.Int64 => (int)value.AsInt64,
            BsonType.Double => (int)value.AsDouble,
            _ => 0
        };
    }

    private async Task HandleRejectChannelTransferAsync(IRequestInput input, string callbackData)
    {
        // Parse callback data: reject_channel_transfer:{channelId}:{fromUserId}
        var parts = callbackData.Split(':');
        if (parts.Length != 3)
            return;

        if (!long.TryParse(parts[1], out var channelId))
            return;

        if (!long.TryParse(parts[2], out var fromUserId))
            return;

        // Find pending transfer
        var transfersCol = database.GetCollection<BsonDocument>("channel_pending_transfers");
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("ChannelId", channelId),
            Builders<BsonDocument>.Filter.Eq("ToUserId", input.UserId),
            Builders<BsonDocument>.Filter.Eq("FromUserId", fromUserId)
        );

        var transfer = await transfersCol.Find(filter).FirstOrDefaultAsync();
        if (transfer == null)
            return;

        // Delete pending transfer
        await transfersCol.DeleteOneAsync(filter);

        // Get channel info
        var channelCol = database.GetCollection<BsonDocument>("eventflow-channelreadmodel");
        var channel = await channelCol.Find(Builders<BsonDocument>.Filter.Eq("ChannelId", channelId)).FirstOrDefaultAsync();
        if (channel == null)
            return;

        var channelTitle = channel["Title"].AsString;

        // Get new owner name for notification
        var userCol = database.GetCollection<BsonDocument>("eventflow-userreadmodel");
        var newOwner = await userCol.Find(Builders<BsonDocument>.Filter.Eq("UserId", input.UserId)).FirstOrDefaultAsync();
        var newOwnerName = "User";
        if (newOwner != null)
        {
            newOwnerName = newOwner.Contains("FirstName") ? newOwner["FirstName"].AsString : "User";
            if (newOwner.Contains("LastName") && !newOwner["LastName"].IsBsonNull)
            {
                newOwnerName += " " + newOwner["LastName"].AsString;
            }
        }

        // Send notification to old owner
        var messageText = $"⚠️ Channel Transfer Rejected: {channelTitle}\n\n" +
                         $"You recently transferred ownership of this channel to {newOwnerName}. " +
                         $"The user has rejected the transfer, so the channel has been assigned back to you.";

        var sendInput = new SendMessageInput(
            new RequestInfo(
                ConnectionId: string.Empty,
                SessionId: 0,
                ReqMsgId: 0,
                UserId: 777000, // Telegram service bot
                AccessHashKeyId: 0,
                AuthKeyId: 0,
                PermAuthKeyId: 0,
                RequestId: Guid.NewGuid(),
                Layer: 222,
                Date: DateTime.UtcNow.ToTimestamp(),
                DeviceType: DeviceType.Android
            ),
            777000,
            new Peer(PeerType.User, fromUserId),
            messageText,
            Random.Shared.NextInt64(),
            sendMessageType: SendMessageType.Text,
            messageType: MessageType.Text
        );

        await messageAppService.SendMessageAsync([sendInput]);

        logger.LogInformation(
            "Channel transfer rejected: channelId={ChannelId} fromUserId={FromUserId} toUserId={ToUserId}",
            channelId, fromUserId, input.UserId);
    }
}
