
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Widgets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Change the public or chat data of a widget in an inline message sent by the current bot.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.editInlineBotMessageWidgetData" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ] [Bot ] [Anonymous ]
/// </remarks>
public sealed class EditInlineBotMessageWidgetDataHandler(
    IUserAppService userAppService,
    IInlineBotMessageStore inlineBotMessageStore,
    IQueryProcessor queryProcessor,
    ICommandBus commandBus,
    WidgetDataRateLimiter rateLimiter)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestEditInlineBotMessageWidgetData, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input, MyTelegram.Schema.Messages.RequestEditInlineBotMessageWidgetData obj)
    {
        if (await userAppService.GetAsync(input.UserId) is not { Bot: true })
        {
            RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();
        }

        var (valid, ownerId, inlineMessageId, accessHash, isLegacy) = InlineBotMessageStore.Decode(obj.Id);
        if (!valid)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var record = await inlineBotMessageStore.GetAsync(inlineMessageId);
        if (record == null || record.BotUserId != input.UserId ||
            (!isLegacy && ownerId != record.OwnerPeerId) ||
            (isLegacy && ownerId != 0 && ownerId != record.OwnerPeerId &&
             ownerId != unchecked((int)(record.OwnerPeerId & 0xFFFFFFFFL))) ||
            record.MessageId <= 0)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        if (record!.AccessHash != accessHash)
        {
            new RpcError(400, "ACCESS_HASH_INVALID").ThrowRpcError();
        }

        var message = await queryProcessor.ProcessAsync(
            new GetMessageByIdQuery(MessageId.Create(record.OwnerPeerId, record.MessageId).Value));
        if (message == null || (message.ViaBotId ?? message.SenderUserId) != input.UserId)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var stored = message!.Media2 ?? message.Media.ToTObject<IMessageMedia>();
        if (stored is not TMessageMediaWidget)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }
        var widget = (TMessageMediaWidget)stored;

        var publicData = widget.PublicData;
        var publicDataHash = widget.PublicDataHash;
        if (obj.PublicData != null)
        {
            (publicData, publicDataHash) = WidgetDataHelper.Validate(obj.PublicData);
        }

        var chatData = widget.ChatData;
        if (obj.ChatData != null)
        {
            (chatData, _) = WidgetDataHelper.Validate(obj.ChatData);
        }

        if (await rateLimiter.TryAcquireMessageAsync(input.UserId, widget.WidgetId,
                message.OwnerPeerId, message.MessageId) is { } waitSeconds)
            RpcErrors.RpcErrors420.FloodWaitX.ThrowRpcError(waitSeconds);

        var updated = new TMessageMediaWidget
        {
            Width = widget.Width,
            Height = widget.Height,
            Payload = widget.Payload,
            IsCopy = widget.IsCopy,
            CanQuery = widget.CanQuery,
            BackgroundQuery = widget.BackgroundQuery,
            PublicData = publicData,
            PublicDataHash = publicDataHash,
            ChatData = chatData,
            WidgetId = widget.WidgetId
        };

        var requestInfo = input.ToRequestInfo() with
        {
            ReqMsgId = 0,
            RequestId = Guid.NewGuid(),
            AuthKeyId = 0,
            PermAuthKeyId = 0
        };
        await commandBus.PublishAsync(new EditOutboxMessageCommand(
            MessageId.Create(message.OwnerPeerId, message.MessageId),
            requestInfo,
            message.MessageId,
            null,
            CurrentDate,
            message.Entities2,
            updated,
            message.ReplyMarkup2,
            message.InvertMedia,
            message.Hashtags,
            richMessage: message.RichMessage));

        return new TBoolTrue();
    }
}

