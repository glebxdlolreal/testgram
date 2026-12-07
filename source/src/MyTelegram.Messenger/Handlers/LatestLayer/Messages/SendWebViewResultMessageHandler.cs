using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Terminate webview interaction started with <a href="https://corefork.telegram.org/method/messages.requestWebView">messages.requestWebView</a>, sending the specified message to the chat on behalf of the user.
/// Possible errors
/// Code Type Description
/// 400 QUERY_ID_INVALID The query ID is invalid.
/// 400 USER_BOT_REQUIRED This method can only be called by a bot.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.sendWebViewResultMessage"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✖] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class SendWebViewResultMessageHandler(
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor,
    IMediaHelper mediaHelper,
    MyTelegram.Messenger.Services.Gifs.IInlineResultMediaResolver mediaResolver,
    IEventBus eventBus) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSendWebViewResultMessage, MyTelegram.Schema.IWebViewMessageSent>
{
    protected override async Task<MyTelegram.Schema.IWebViewMessageSent> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestSendWebViewResultMessage obj)
    {
        var botReadModel = await queryProcessor.ProcessAsync(new GetUserByIdQuery(input.UserId));
        if (botReadModel == null || !botReadModel.Bot)
        {
            RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();
        }

        if (!long.TryParse(obj.BotQueryId, out var queryId) || queryId <= 0)
        {
            RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
        }

        var inputSendMessage = GetSendMessage(obj.Result);
        if (obj.Result is not TInputBotInlineResultGame && inputSendMessage is TInputBotInlineMessageGame)
        {
            RpcErrors.RpcErrors400.SendMessageGameInvalid.ThrowRpcError();
        }

        var collection = mongoDatabase.GetCollection<BsonDocument>(WebViewSessionStore.CollectionName);
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("query_id", queryId),
            Builders<BsonDocument>.Filter.Eq("bot_id", input.UserId));

        // Atomically consume the session so repeated calls cannot double-post the message.
        var session = await collection.FindOneAndDeleteAsync(filter);
        if (session == null)
        {
            RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
        }

        var expiresAt = GetInt32(session!, "expires_at");
        if (expiresAt > 0 && expiresAt < CurrentDate)
        {
            RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
        }

        var userId = GetInt64(session!, "user_id");
        var peer = new Peer((PeerType)GetInt64(session!, "peer_type"), GetInt64(session!, "peer_id"));
        var silent = session!.TryGetValue("silent", out var silentVal) && silentVal.IsBoolean && silentVal.AsBoolean;
        var replyToBytes = session.TryGetValue("reply_to", out var replyVal) && replyVal.BsonType == BsonType.Binary
            ? replyVal.AsBsonBinaryData.Bytes
            : null;
        Peer? sendAs = null;
        if (session.TryGetValue("send_as_peer_type", out var sat) && !sat.IsBsonNull &&
            session.TryGetValue("send_as_peer_id", out var sai) && !sai.IsBsonNull)
        {
            sendAs = new Peer((PeerType)GetInt64(session, "send_as_peer_type"), GetInt64(session, "send_as_peer_id"));
        }

        var sendMessage = InlineResultConverter.ToBotInlineMessage(inputSendMessage);
        var media = await mediaResolver.ResolveSendMediaAsync(userId, obj.Result, input.Layer);
        var entities = InlineResultConverter.GetMessageEntities(sendMessage);
        var replyMarkup = InlineResultConverter.GetReplyMarkup(sendMessage);
        var messageText = media is TMessageMediaGeo or TMessageMediaGeoLive or TMessageMediaVenue or TMessageMediaContact
            ? string.Empty
            : InlineResultConverter.GetMessageText(sendMessage);

        // Route onto command-server so message ids do not collide with query-server and
        // updateWebViewResultSent is pushed right after the message is queued.
        await eventBus.PublishAsync(new SendWebViewMessageCommandEvent(
            userId,
            0,
            input.Layer,
            peer,
            messageText,
            Random.Shared.NextInt64(),
            media == null ? SendMessageType.Text : SendMessageType.Media,
            media == null ? MessageType.Text : mediaHelper.GeMessageType(media),
            EntitiesBytes: entities?.ToBytes(),
            MediaBytes: media?.ToBytes(),
            ReplyMarkupBytes: replyMarkup?.ToBytes(),
            InputReplyToBytes: replyToBytes is { Length: > 0 } ? replyToBytes : null,
            Silent: silent,
            SendAs: sendAs,
            ViaBotId: input.UserId,
            NotifyWebViewResultUserId: userId,
            NotifyWebViewQueryId: queryId));

        return new TWebViewMessageSent();
    }

    private static IInputBotInlineMessage GetSendMessage(IInputBotInlineResult result)
    {
        return result switch
        {
            TInputBotInlineResult r => r.SendMessage,
            TInputBotInlineResultPhoto r => r.SendMessage,
            TInputBotInlineResultDocument r => r.SendMessage,
            TInputBotInlineResultGame r => r.SendMessage,
            _ => new TInputBotInlineMessageText { Message = string.Empty }
        };
    }

    private static int GetInt32(BsonDocument doc, string name) => (int)GetInt64(doc, name);

    private static long GetInt64(BsonDocument doc, string name)
    {
        if (!doc.TryGetValue(name, out var value))
        {
            return 0;
        }

        return value.BsonType switch
        {
            BsonType.Int32 => value.AsInt32,
            BsonType.Int64 => value.AsInt64,
            BsonType.Double => (long)value.AsDouble,
            _ => 0
        };
    }
}
