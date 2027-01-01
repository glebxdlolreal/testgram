
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Messenger.Services.Bots;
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
        var message = rows.Single();
        var storedMedia = message.Media2 ?? message.Media?.ToTObject<IMessageMedia>();
        if (storedMedia is not TMessageMediaWidget { CanQuery: true })
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }
        var widget = (TMessageMediaWidget)storedMedia;

        var botId = message.ViaBotId ?? message.SenderUserId;
        if (await queryProcessor.ProcessAsync(new GetUserByIdQuery(botId)) is not { Bot: true, IsDeleted: not true })
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        }

        await BotCommunication.CheckAccessAsync(database, botId, input.UserId);

        var peer = new Peer(message.ToPeerType, message.ToPeerId);
        var queryId = Random.Shared.NextInt64(1, long.MaxValue);
        var update = new TUpdateBotWidgetQuery
        {
            QueryId = queryId,
            QueryType = obj.QueryType,
            UserId = input.UserId,
            Peer = ToTlPeer(peer),
            MsgId = obj.MsgId,
            ChatInstance = HashCode.Combine(peer.PeerId, input.UserId),
            ChatType = peer.PeerType switch
            {
                PeerType.Channel => "channel",
                PeerType.Chat => "group",
                _ => "private"
            },
            Data = obj.Data,
            WidgetId = widget.WidgetId
        };

        var result = await botUpdatesSender.SendQueryAndWaitAsync(
            PendingCollection,
            queryId,
            botId,
            update,
            new BsonDocument
            {
                ["user_id"] = input.UserId,
                ["peer_id"] = peer.PeerId,
                ["msg_id"] = obj.MsgId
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

    private static IPeer ToTlPeer(Peer peer) => peer.PeerType switch
    {
        PeerType.Channel => new TPeerChannel { ChannelId = peer.PeerId },
        PeerType.Chat => new TPeerChat { ChatId = peer.PeerId },
        _ => new TPeerUser { UserId = peer.PeerId }
    };
}

