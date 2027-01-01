using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Schema.Extensions;
using MyTelegram.Services.Extensions;

namespace MyTelegram.Messenger.CommandServer.EventHandlers;

/// <summary>
/// Executes WebView / Mini App message writes and bot emoji status mutations on the command server
/// so message IDs and aggregate versions never collide with the query server.
/// </summary>
public class BotWebEventCommandEventHandler(
    IMessageAppService messageAppService,
    ICommandBus commandBus,
    IUserAppService userAppService,
    IObjectMessageSender objectMessageSender,
    ILogger<BotWebEventCommandEventHandler> logger)
    : IEventHandler<SendWebViewMessageCommandEvent>,
      IEventHandler<UpdateBotUserEmojiStatusCommandEvent>,
      ITransientDependency
{
    public async Task HandleEventAsync(SendWebViewMessageCommandEvent eventData)
    {
        try
        {
            RequestInfo requestInfo;
            if (eventData.ReplyRequestInfo != null)
            {
                requestInfo = eventData.ReplyRequestInfo;
            }
            else
            {
                var input = new RequestInput(
                    string.Empty,
                    ConnectionType.UnKnown,
                    Guid.NewGuid(),
                    0,
                    0,
                    0,
                    eventData.SenderUserId,
                    eventData.PermAuthKeyId,
                    eventData.PermAuthKeyId,
                    eventData.Layer,
                    DateTime.UtcNow.ToTimestamp(),
                    DeviceType.Unknown,
                    string.Empty,
                    0,
                    0);
                requestInfo = input.ToRequestInfo() with { ReqMsgId = 0 };
            }

            var entities = Deserialize<TVector<IMessageEntity>>(eventData.EntitiesBytes);
            var media = Deserialize<IMessageMedia>(eventData.MediaBytes);
            var replyMarkup = Deserialize<IReplyMarkup>(eventData.ReplyMarkupBytes);
            var messageAction = Deserialize<IMessageAction>(eventData.MessageActionBytes);
            var inputReplyTo = Deserialize<IInputReplyTo>(eventData.InputReplyToBytes);

            var sendInput = new SendMessageInput(
                requestInfo,
                eventData.SenderUserId,
                eventData.ToPeer,
                eventData.Message,
                eventData.RandomId,
                entities: entities,
                inputReplyTo: inputReplyTo,
                clearDraft: eventData.ClearDraft,
                media: media,
                sendMessageType: eventData.SendMessageType,
                messageType: eventData.MessageType,
                messageAction: messageAction,
                replyMarkup: replyMarkup,
                sendAs: eventData.SendAs,
                inputQuickReplyShortcut: Deserialize<IInputQuickReplyShortcut>(eventData.InlineOptions?.QuickReplyShortcut),
                savedPeerId: eventData.InlineOptions?.SavedUserId is long savedId ? new Peer(PeerType.User, savedId) : null,
                silent: eventData.Silent,
                scheduleDate: eventData.ScheduleDate,
                invertMedia: eventData.InlineOptions?.InvertMedia == true)
            {
                InlinePaidStarsLimit = eventData.InlineOptions?.AllowPaidStars,
                ViaBotId = eventData.ViaBotId,
                GuestInlineId = eventData.GuestInlineId,
                BotInlineId = eventData.BotInlineId,
                RichMessage = eventData.RichMessage
            };

            await messageAppService.SendMessageAsync([sendInput]);

            // Notify the user who opened the Mini App that the bot answered via
            // messages.sendWebViewResultMessage so clients close the webview.
            // See https://corefork.telegram.org/constructor/updateWebViewResultSent
            if (eventData.NotifyWebViewResultUserId is > 0 and var notifyUserId &&
                eventData.NotifyWebViewQueryId is > 0 and var queryId)
            {
                await objectMessageSender.PushMessageToPeerAsync(
                    new Peer(PeerType.User, notifyUserId),
                    new TUpdates
                    {
                        Updates = new TVector<IUpdate>(new TUpdateWebViewResultSent { QueryId = queryId }),
                        Users = new TVector<IUser>(),
                        Chats = new TVector<IChat>(),
                        Date = DateTime.UtcNow.ToTimestamp(),
                        Seq = 0
                    });
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Failed to process SendWebViewMessageCommandEvent sender={Sender} peer={PeerType}:{PeerId}",
                eventData.SenderUserId, eventData.ToPeer.PeerType, eventData.ToPeer.PeerId);

            if (eventData.ReplyRequestInfo is { ReqMsgId: > 0 } replyInfo)
            {
                await SendRpcErrorAsync(replyInfo, ex);
            }
        }
    }

    public async Task HandleEventAsync(UpdateBotUserEmojiStatusCommandEvent eventData)
    {
        try
        {
            if (eventData.EmojiStatus?.CollectibleId != null)
            {
                await commandBus.PublishAsync(new UpdateColorCommand(
                    UserId.Create(eventData.TargetUserId),
                    eventData.RequestInfo with { ReqMsgId = 0 },
                    null,
                    true));
            }

            await commandBus.PublishAsync(new UpdateEmojiStatusCommand(
                UserId.Create(eventData.TargetUserId),
                eventData.RequestInfo,
                eventData.EmojiStatus));
            userAppService.InvalidateCache(eventData.TargetUserId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to process UpdateBotUserEmojiStatusCommandEvent for user {TargetUserId}",
                eventData.TargetUserId);

            if (eventData.RequestInfo.ReqMsgId > 0)
            {
                await SendRpcErrorAsync(eventData.RequestInfo, ex);
            }
        }
    }

    private async Task SendRpcErrorAsync(RequestInfo requestInfo, Exception ex)
    {
        var (errorCode, errorMessage) = ex switch
        {
            RpcException rpcEx => (rpcEx.RpcError.ErrorCode, rpcEx.RpcError.Message),
            _ => (MyTelegramConsts.InternalErrorCode, MyTelegramConsts.InternalErrorMessage)
        };

        var rpcResult = new TRpcResult
        {
            ReqMsgId = requestInfo.ReqMsgId,
            Result = new TRpcError { ErrorCode = errorCode, ErrorMessage = errorMessage }
        };
        await objectMessageSender.SendMessageToPeerAsync(requestInfo, rpcResult);
    }

    private static T? Deserialize<T>(byte[]? bytes) where T : class, IObject
    {
        if (bytes is not { Length: > 0 })
        {
            return null;
        }

        var buffer = new ReadOnlyMemory<byte>(bytes);
        return buffer.Read<T>();
    }
}
