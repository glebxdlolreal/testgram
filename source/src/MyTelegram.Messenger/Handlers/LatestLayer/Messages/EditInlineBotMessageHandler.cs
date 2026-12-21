using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Dice;
using MyTelegram.Messenger.Services.GeoLive;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Edit an inline bot message.
/// Possible errors
/// Code Type Description
/// 400 ACCESS_HASH_INVALID The provided access hash is invalid.
/// 400 BUTTON_DATA_INVALID The data of one or more of the buttons you provided is invalid.
/// 400 ENTITY_BOUNDS_INVALID A specified <a href="https://corefork.telegram.org/api/entities#entity-length">entity offset or length</a> is invalid.
/// 400 MESSAGE_EMPTY The provided message is empty.
/// 400 MESSAGE_ID_INVALID The provided message id is invalid.
/// 400 MESSAGE_NOT_MODIFIED The provided message data is identical to the previous message data, the message wasn't modified.
/// 400 REPLY_MARKUP_INVALID The provided reply markup is invalid.
/// 400 USER_BOT_REQUIRED This method can only be called by a bot.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.editInlineBotMessage"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✖] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class EditInlineBotMessageHandler(
    IUserAppService userAppService,
    IInlineBotMessageStore inlineBotMessageStore,
    IQueryProcessor queryProcessor,
    IMongoDatabase mongoDatabase,
    IMediaHelper mediaHelper,
    IMessageAppService messageAppService,
    ICommandBus commandBus,
    IDataEncryptionHelper dataEncryptionHelper,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    IUrlAuthService urlAuthService,
    Services.Ai.IRichMessageService richMessages,
    IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestEditInlineBotMessage, IBool>
{
    private const string MessagesCollectionName = "eventflow-messagereadmodel";
    private const int MaxCallbackButtonDataBytes = 64;

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestEditInlineBotMessage obj)
    {
        var botUser = await userAppService.GetAsync(input.UserId);
        if (botUser == null || !botUser.Bot)
        {
            RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();
        }

        MessageLengthHelper.ValidateMessage(obj.Message, appConfigHelper);

        var (valid, ownerId, inlineMessageId, accessHash, isLegacy) = InlineBotMessageStore.Decode(obj.Id);
        if (!valid)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var record = await inlineBotMessageStore.GetAsync(inlineMessageId);
        if (record == null)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        if (isLegacy)
        {
            if (ownerId != 0 &&
                ownerId != record!.OwnerPeerId &&
                ownerId != unchecked((int)(record.OwnerPeerId & 0xFFFFFFFFL)))
            {
                RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
            }
        }
        else if (ownerId != record!.OwnerPeerId)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        if (record!.BotUserId != input.UserId)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        if (record.AccessHash != accessHash)
        {
            new RpcError(400, "ACCESS_HASH_INVALID").ThrowRpcError();
        }

        ValidateReplyMarkup(obj.ReplyMarkup);
        var normalizedReplyMarkup = await urlAuthService.NormalizeAsync(input.UserId, obj.ReplyMarkup);

        var messageReadModel = await ResolveMessageAsync(record);
        if (messageReadModel == null)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        if ((messageReadModel!.ViaBotId ?? messageReadModel.SenderUserId) != input.UserId ||
            (messageReadModel.BotInlineId ?? messageReadModel.GuestInlineId) is int bound && bound != inlineMessageId)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var richMessage = obj.RichMessage == null ? null : await richMessages.StoreAsync(input, obj.RichMessage);
        var storedMedia = messageReadModel.Media2 ?? messageReadModel.Media.ToTObject<IMessageMedia>();
        IMessageMedia? media = null;
        if (obj.Media != null)
        {
            DiceMediaGuard.ThrowIfDice(obj.Media);

            if (obj.Media is TInputMediaEmpty)
            {
                media = new TMessageMediaEmpty();
            }
            else if (obj.Media is TInputMediaGeoLive editGeoLive)
            {
                if (storedMedia is not TMessageMediaGeoLive oldGeoLive)
                {
                    RpcErrors.RpcErrors400.MediaPrevInvalid.ThrowRpcError();
                    return null!;
                }

                GeoLiveHelper.Validate(editGeoLive, forEdit: true);
                media = GeoLiveHelper.BuildEditedMedia(editGeoLive, oldGeoLive, messageReadModel.Date, CurrentDate);
            }
            else
            {
                media = await mediaHelper.SaveMediaAsync(obj.Media, input.UserId);
            }
        }
        else if (obj.NoWebpage && storedMedia is TMessageMediaWebPage)
        {
            media = new TMessageMediaEmpty();
        }

        var peer = new Peer(record.ToPeerType, record.ToPeerId);
        var messageTextEdited = obj.Message != null;
        var message = messageTextEdited ? obj.Message! : messageReadModel.Message;

        var hasMedia = media is not null and not TMessageMediaEmpty ||
                       (media == null && storedMedia is not null and not TMessageMediaEmpty);
        if (hasMedia)
        {
            MessageLengthHelper.ValidateCaption(obj.Message, isPremium: false, appConfigHelper);
        }
        else if (string.IsNullOrEmpty(message) && richMessage == null &&
                 (messageTextEdited || messageReadModel.RichMessage == null) &&
                 (messageTextEdited || messageReadModel.EncryptedData is not { Length: > 0 }))
        {
            RpcErrors.RpcErrors400.MessageEmpty.ThrowRpcError();
        }

        var entities = messageTextEdited || obj.Entities != null
            ? (await messageAppService.ProcessMessageEntitiesAsync(obj.Message, obj.Entities, peer)).Entities
            : messageReadModel.Entities2;

        var hashtags = messageTextEdited
            ? messageAppService.GetHashtags(obj.Message)
            : messageReadModel.Hashtags;

        var effectiveRich = richMessage ?? (messageTextEdited ? null : messageReadModel.RichMessage);
        if ((effectiveRich?.Data).AsSpan().SequenceEqual(messageReadModel.RichMessage?.Data) &&
            IsMessageNotModified(messageReadModel, message, messageTextEdited, entities, media, normalizedReplyMarkup, obj.InvertMedia))
        {
            RpcErrors.RpcErrors400.MessageNotModified.ThrowRpcError();
        }

        byte[]? encryptedData = null;
        byte[]? inboxMessageEncryptedData = null;
        var encryptionConfig = options.CurrentValue.EncryptionConfig;
        if (messageTextEdited && encryptionConfig is { Enabled: true, MessageKeys.Count: > 0 })
        {
            var keyConfig = encryptionConfig.MessageKeys[0];
            var encryptionKey = Encoding.UTF8.GetBytes(keyConfig.Key);
            encryptedData = dataEncryptionHelper.Encrypt(keyConfig.Id, encryptionKey, record.OwnerPeerId, message);
            if (record.ToPeerType == PeerType.User && record.ToPeerId != record.SenderUserId)
            {
                inboxMessageEncryptedData = dataEncryptionHelper.Encrypt(keyConfig.Id, encryptionKey, record.ToPeerId, message);
            }

            message = string.Empty;
        }

        // Detached RequestInfo (ReqMsgId = 0, unique RequestId) suppresses sending TUpdates as the
        // RPC reply (editInlineBotMessage returns Bool) while avoiding EventFlow deduplication and
        // ensuring updates are pushed to all chat participants.
        var editRequestInfo = input.ToRequestInfo() with
        {
            ReqMsgId = 0,
            RequestId = Guid.NewGuid(),
            AuthKeyId = 0,
            PermAuthKeyId = 0
        };

        var command = new EditOutboxMessageCommand(
            MessageId.Create(record.OwnerPeerId, messageReadModel.MessageId),
            editRequestInfo,
            messageReadModel.MessageId,
            messageTextEdited ? message : null,
            CurrentDate,
            entities,
            media,
            normalizedReplyMarkup,
            obj.InvertMedia,
            hashtags,
            encryptedData,
            inboxMessageEncryptedData,
            richMessage: richMessage);

        await commandBus.PublishAsync(command);

        return new TBoolTrue();
    }

    private async Task<IMessageReadModel?> ResolveMessageAsync(InlineBotMessageRecord record)
    {
        if (record.MessageId > 0)
        {
            return await queryProcessor.ProcessAsync(
                new GetMessageByIdQuery(MessageId.Create(record.OwnerPeerId, record.MessageId).Value));
        }

        // SendInlineBotResultHandler dispatches asynchronously via SendWebViewMessageCommandEvent,
        // so the first edit resolves the created message by owner/peer/sender/bot/date and caches
        // its MessageId back in inline_bot_messages for subsequent edits.
        var filterBuilder = Builders<BsonDocument>.Filter;
        var filters = new List<FilterDefinition<BsonDocument>>
        {
            filterBuilder.Eq("OwnerPeerId", record.OwnerPeerId),
            filterBuilder.Eq("ToPeerId", record.ToPeerId),
            filterBuilder.Eq("SenderUserId", record.SenderUserId),
            filterBuilder.Eq("ViaBotId", record.BotUserId),
            filterBuilder.Gte("Date", record.Date - 5)
        };
        if (record.MessageId < 0)
            filters.Add(filterBuilder.Eq(record.MessageId == InlineBotMessageStore.PendingInline ? "BotInlineId" : "GuestInlineId", record.InlineMessageId));
        else
        {
            // Only legacy sends lacked a correlation id.
            filters.Add(filterBuilder.Eq("GuestInlineId", BsonNull.Value));
            filters.Add(filterBuilder.Eq("BotInlineId", BsonNull.Value));
            var claimedIds = await inlineBotMessageStore.GetClaimedMessageIdsAsync(record.OwnerPeerId, record.ToPeerId, record.BotUserId);
            if (claimedIds.Count > 0) filters.Add(filterBuilder.Nin("MessageId", claimedIds));
        }

        var doc = await mongoDatabase.GetCollection<BsonDocument>(MessagesCollectionName)
            .Find(filterBuilder.And(filters))
            .Sort(Builders<BsonDocument>.Sort.Ascending("MessageId"))
            .Project(Builders<BsonDocument>.Projection.Include("MessageId"))
            .FirstOrDefaultAsync();

        if (doc == null || !doc.TryGetValue("MessageId", out var msgIdVal))
        {
            return null;
        }

        var resolvedMessageId = msgIdVal.BsonType switch
        {
            BsonType.Int32 => msgIdVal.AsInt32,
            BsonType.Int64 => (int)msgIdVal.AsInt64,
            BsonType.Double => (int)msgIdVal.AsDouble,
            _ => 0
        };

        if (resolvedMessageId <= 0)
        {
            return null;
        }

        await inlineBotMessageStore.UpdateMessageIdAsync(record.InlineMessageId, resolvedMessageId);
        return await queryProcessor.ProcessAsync(
            new GetMessageByIdQuery(MessageId.Create(record.OwnerPeerId, resolvedMessageId).Value));
    }

    private static void ValidateReplyMarkup(IReplyMarkup? replyMarkup)
    {
        if (replyMarkup == null)
        {
            return;
        }

        if (replyMarkup is not TReplyInlineMarkup inlineMarkup)
        {
            RpcErrors.RpcErrors400.ReplyMarkupInvalid.ThrowRpcError();
            return;
        }

        if (inlineMarkup.Rows == null)
        {
            return;
        }

        foreach (var row in inlineMarkup.Rows)
        {
            if (row is not TKeyboardInlineButtonRow buttonRow || buttonRow.Buttons == null)
            {
                continue;
            }

            foreach (var button in buttonRow.Buttons)
            {
                if (button is TKeyboardInlineButton { Type: TInlineButtonTypeCallback cb } &&
                    (cb.Data.IsEmpty || cb.Data.Length > MaxCallbackButtonDataBytes))
                {
                    RpcErrors.RpcErrors400.ButtonDataInvalid.ThrowRpcError();
                }
            }
        }
    }

    private static bool IsMessageNotModified(
        IMessageReadModel stored,
        string newMessage,
        bool messageTextEdited,
        TVector<IMessageEntity>? newEntities,
        IMessageMedia? newMedia,
        IReplyMarkup? newReplyMarkup,
        bool newInvertMedia)
    {
        // When message text is stored encrypted, skip plaintext comparison if text was edited.
        if (messageTextEdited && stored.EncryptedData is { Length: > 0 })
        {
            return false;
        }

        if (newMedia != null)
        {
            var storedMedia = stored.Media2 ?? stored.Media.ToTObject<IMessageMedia>();
            if (!TlBytesEqual(storedMedia, newMedia))
            {
                return false;
            }
        }

        if (!string.Equals(stored.Message ?? string.Empty, newMessage ?? string.Empty, StringComparison.Ordinal))
        {
            return false;
        }

        if (stored.InvertMedia != newInvertMedia)
        {
            return false;
        }

        if (!TlBytesEqual(stored.Entities2, newEntities))
        {
            return false;
        }

        var storedMarkup = stored.ReplyMarkup2 ?? stored.ReplyMarkup.ToTObject<IReplyMarkup>();
        if (!TlBytesEqual(storedMarkup, newReplyMarkup))
        {
            return false;
        }

        return true;
    }

    private static bool TlBytesEqual<T>(T? a, T? b) where T : class, IObject
    {
        if (a == null && b == null)
        {
            return true;
        }

        if (a == null || b == null)
        {
            return false;
        }

        return a.ToBytes().AsSpan().SequenceEqual(b.ToBytes());
    }
}
