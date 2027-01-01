
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Widgets;
using MyTelegram.Messenger.Services.Wallets;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getBotWidgetQueryAnswer" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ] [Bot ] [Anonymous ]
/// </remarks>
public sealed class GetBotWidgetQueryAnswerHandler(
    IAiMessageAccess messageAccess,
    IQueryProcessor queryProcessor,
    IMongoDatabase database,
    IBotUpdatesSender botUpdatesSender,
    IPeerHelper peerHelper,
    IChannelAppService channelAppService,
    IInlineBotMessageStore inlineBotMessageStore,
    WalletService walletService,
    IOptions<MyTelegramMessengerServerOptions> options,
    IOptions<WidgetQueryValidationOptions> widgetOptions,
    ILogger<GetBotWidgetQueryAnswerHandler> logger)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetBotWidgetQueryAnswer, MyTelegram.Schema.Messages.IBotWidgetQueryAnswer>
{
    private const string PendingCollection = "pending_widget_queries";

    protected override async Task<MyTelegram.Schema.Messages.IBotWidgetQueryAnswer> HandleCoreAsync(
        IRequestInput input, MyTelegram.Schema.Messages.RequestGetBotWidgetQueryAnswer obj)
    {
        if (obj.Data.Length is < 1 or > 64)
        {
            RpcErrors.RpcErrors400.DataInvalid.ThrowRpcError();
        }

        var (_, rows) = await messageAccess.ReadAsync(input, obj.Peer, [obj.MsgId]);
        var message = rows.SingleOrDefault();
        if (message == null)
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        var storedMedia = message.Media2 ?? message.Media?.ToTObject<IMessageMedia>();
        if (storedMedia is not TMessageMediaWidget { CanQuery: true })
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }
        var widget = (TMessageMediaWidget)storedMedia;

        var botId = widget.WidgetId is long widgetId
            ? await ResolveWidgetOwnerAsync(widgetId)
            : message.ViaBotId ?? message.SenderUserId;
        if (await queryProcessor.ProcessAsync(new GetUserByIdQuery(botId)) is not { Bot: true, IsDeleted: not true })
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        }

        await BotCommunication.CheckAccessAsync(database, botId, input.UserId);

        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerType == PeerType.Empty)
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        var chatPeer = peer.PeerType == PeerType.User ? new Peer(PeerType.User, input.UserId) : peer;
        var channel = chatPeer.PeerType == PeerType.Channel
            ? await channelAppService.GetAsync((long?)chatPeer.PeerId)
            : null;
        var chatType = WebAppInitDataBuilder.ResolveChatType(chatPeer, input.UserId, botId, channel);
        var chatInstance = long.Parse(WebAppInitDataBuilder.ComputeChatInstance(botId, chatPeer, null),
            System.Globalization.CultureInfo.InvariantCulture);
        var walletCard = WidgetQueryValidation.Validate(obj.QueryType, botId, widgetOptions.Value.SignDomainTemplate)
            ? await walletService.GetCardAsync(input.UserId)
            : null;
        var queryId = Random.Shared.NextInt64(1, long.MaxValue);
        IUpdate update;
        if (widget.IsCopy && widget.WidgetId is long sharedWidgetId)
        {
            update = new TUpdateBotWidgetCopyQuery
            {
                QueryId = queryId,
                QueryType = obj.QueryType,
                UserId = input.UserId,
                Data = obj.Data,
                WidgetId = sharedWidgetId,
                WalletCard = walletCard
            };
        }
        else if (message.BotInlineId.HasValue || message.ViaBotId.HasValue)
        {
            update = new TUpdateInlineBotWidgetQuery
            {
                QueryId = queryId,
                QueryType = obj.QueryType,
                UserId = input.UserId,
                InlineMessageId = await inlineBotMessageStore.GetCallbackIdAsync(botId, message,
                    options.Value.ThisDcId),
                ChatInstance = chatInstance,
                ChatType = chatType,
                Data = obj.Data,
                WidgetId = widget.WidgetId,
                WalletCard = walletCard
            };
        }
        else
        {
            update = new TUpdateBotWidgetQuery
            {
                QueryId = queryId,
                QueryType = obj.QueryType,
                UserId = input.UserId,
                Peer = ToTlPeer(chatPeer),
                MsgId = peer.PeerType == PeerType.User && message.SenderMessageId > 0
                    ? message.SenderMessageId : message.MessageId,
                ChatInstance = chatInstance,
                ChatType = chatType,
                Data = obj.Data,
                WidgetId = widget.WidgetId,
                WalletCard = walletCard
            };
        }

        var result = await botUpdatesSender.SendQueryAndWaitAsync(
            PendingCollection,
            queryId,
            botId,
            update,
            new BsonDocument
            {
                ["user_id"] = input.UserId,
                ["peer_id"] = peer.PeerId,
                ["msg_id"] = message.MessageId,
                ["widget_id"] = widget.WidgetId ?? 0,
                ["widget_copy"] = widget.IsCopy
            });

        if (!result.Success || result.Document == null)
        {
            logger.LogWarning("Bot did not answer widget query: botId={BotId} queryId={QueryId}", botId, queryId);
            new RpcError(400, "BOT_RESPONSE_TIMEOUT").ThrowRpcError();
        }

        var answer = result.Document.TryGetValue("result", out var value) && value.IsString
            ? value.AsString
            : null;
        return new MyTelegram.Schema.Messages.TBotWidgetQueryAnswer { Result = answer };
    }

    private async Task<long> ResolveWidgetOwnerAsync(long widgetId)
    {
        var row = await database.GetCollection<BsonDocument>("bot_shared_widgets")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", widgetId))
            .FirstOrDefaultAsync();
        if (row == null)
        {
            WidgetExtraRpcErrors.WidgetIdInvalid.ThrowRpcError();
            return 0;
        }
        if (!row.TryGetValue("bot_user_id", out var owner) || !owner.IsNumeric || owner.ToInt64() <= 0)
        {
            WidgetExtraRpcErrors.WidgetIdInvalid.ThrowRpcError();
            return 0;
        }
        return owner.ToInt64();
    }

    private static IPeer ToTlPeer(Peer peer) => peer.PeerType switch
    {
        PeerType.Channel => new TPeerChannel { ChannelId = peer.PeerId },
        PeerType.Chat => new TPeerChat { ChatId = peer.PeerId },
        _ => new TPeerUser { UserId = peer.PeerId }
    };
}

