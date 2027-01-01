
using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Messenger.Services.Widgets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.editMessageWidgetData" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ] [Bot ] [Anonymous ]
/// </remarks>
public sealed class EditMessageWidgetDataHandler(
    IAiMessageAccess messageAccess,
    ICommandBus commandBus,
    WidgetDataRateLimiter rateLimiter)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestEditMessageWidgetData, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input, MyTelegram.Schema.Messages.RequestEditMessageWidgetData obj)
    {
        var (_, rows) = await messageAccess.ReadAsync(input, obj.Peer, [obj.Id]);
        var message = rows.Single();
        if ((message.ViaBotId ?? message.SenderUserId) != input.UserId)
        {
            RpcErrors.RpcErrors403.MessageAuthorRequired.ThrowRpcError();
        }

        var stored = message.Media2 ?? message.Media.ToTObject<IMessageMedia>();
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

        await commandBus.PublishAsync(new EditOutboxMessageCommand(
            MessageId.Create(message.OwnerPeerId, message.MessageId),
            input.ToRequestInfo(),
            message.MessageId,
            null,
            CurrentDate,
            message.Entities2,
            updated,
            message.ReplyMarkup2,
            message.InvertMedia,
            message.Hashtags,
            richMessage: message.RichMessage));

        return null!;
    }
}

