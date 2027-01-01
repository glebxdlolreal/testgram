
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Entities;
using MyTelegram.Messenger.Services.Gifs;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.setBotGuestChatResult" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✖] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class SetBotGuestChatResultHandler(GuestChatService guests, IInlineBotMessageStore store,
    IOptions<MyTelegramMessengerServerOptions> options, IEventBus events, IInlineResultMediaResolver resolver,
    IMessageEntityService entities, IMediaHelper mediaHelper, IAppConfigHelper config, Services.Ai.IRichMessageService richMessages)
    : RpcResultObjectHandler<RequestSetBotGuestChatResult, IInputBotInlineMessageID>
{
    protected override async Task<IInputBotInlineMessageID> HandleCoreAsync(IRequestInput input, RequestSetBotGuestChatResult obj)
    {
        if (!BotCommunication.IsBot(input.UserId)) new RpcError(400, "USER_BOT_REQUIRED").ThrowRpcError();
        var request = await guests.ConsumeAsync(input.UserId, obj.QueryId);
        var peer = new Peer(request.Type, request.Target);
        var (text, entitiesList, markup, media, rich) = await InlineResultConverter.ResolveSendAsync(
            input, input.UserId, obj.Result, richMessages, resolver, mediaHelper);
        if (rich == null && media == null && string.IsNullOrWhiteSpace(text)) RpcErrors.RpcErrors400.MessageEmpty.ThrowRpcError();
        if (text.Length > config.GetInt32Value("message_length_max", 4096)) RpcErrors.RpcErrors400.MessageTooLong.ThrowRpcError();
        var formatting = await entities.ProcessAsync(text, entitiesList, peer, MessageEntityProcessingOptions.ValidateOnly);
        var owner = request.Type == PeerType.Channel ? request.Target : request.User;
        var identifier = await store.RegisterAsync(input.UserId, owner, request.Type, request.Target, -1, request.User,
            CurrentDate, options.Value.ThisDcId);
        await events.PublishAsync(new SendWebViewMessageCommandEvent(request.User, 0, input.Layer, peer, text, obj.QueryId,
            media == null ? SendMessageType.Text : SendMessageType.Media,
            media == null ? MessageType.Text : mediaHelper.GeMessageType(media),
            EntitiesBytes: formatting.Entities?.ToBytes(), MediaBytes: media?.ToBytes(), ReplyMarkupBytes: markup?.ToBytes(),
            InputReplyToBytes: new TInputReplyToMessage { ReplyToMsgId = request.MessageId }.ToBytes(),
            ViaBotId: input.UserId, GuestInlineId: identifier.Id, RichMessage: rich));
        return identifier;
    }
}
