using MyTelegram.Services.Services;
using MyTelegram.Messenger.Services.Premium;
using StackExchange.Redis;
using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Dice;
using MyTelegram.Messenger.Services.PaidMedia;
using MyTelegram.Messenger.Services.PaidMessages;
using MyTelegram.Messenger.Services.Payments;
namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Send a media
/// Possible errors
/// Code Type Description
/// 406 ALLOW_PAYMENT_REQUIRED This peer only accepts <a href="https://corefork.telegram.org/api/paid-messages">paid messages »</a>: this error is only emitted for older layers without paid messages support, so the client must be updated in order to use paid messages.  .
/// 403 ALLOW_PAYMENT_REQUIRED_%d This peer charges %d <a href="https://corefork.telegram.org/api/stars">Telegram Stars</a> per message, but the <code>allow_paid_stars</code> was not set or its value is smaller than %d.
/// 400 BOT_GAMES_DISABLED Games can't be sent to channels.
/// 400 BOT_PAYMENTS_DISABLED Please enable bot payments in botfather before calling this method.
/// 400 BROADCAST_PUBLIC_VOTERS_FORBIDDEN You can't forward polls with public voters.
/// 400 BUSINESS_CONNECTION_INVALID The <code>connection_id</code> passed to the wrapping <a href="https://corefork.telegram.org/api/business">invokeWithBusinessConnection</a> call is invalid.
/// 400 BUSINESS_PEER_INVALID Messages can't be set to the specified peer through the current <a href="https://corefork.telegram.org/api/business#connected-bots">business connection</a>.
/// 400 BUSINESS_PEER_USAGE_MISSING You cannot send a message to a user through a <a href="https://corefork.telegram.org/api/business#connected-bots">business connection</a> if the user hasn't recently contacted us.
/// 400 BUTTON_COPY_TEXT_INVALID The specified <a href="https://corefork.telegram.org/constructor/keyboardButtonCopy">keyboardButtonCopy</a>.<code>copy_text</code> is invalid.
/// 400 BUTTON_DATA_INVALID The data of one or more of the buttons you provided is invalid.
/// 400 BUTTON_POS_INVALID The position of one of the keyboard buttons is invalid (i.e. a Game or Pay button not in the first position, and so on...).
/// 400 BUTTON_TYPE_INVALID The type of one or more of the buttons you provided is invalid.
/// 400 BUTTON_URL_INVALID Button URL invalid.
/// 400 BUTTON_USER_PRIVACY_RESTRICTED The privacy setting of the user specified in a <a href="https://corefork.telegram.org/constructor/inputKeyboardButtonUserProfile">inputKeyboardButtonUserProfile</a> button do not allow creating such a button.
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 406 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 403 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_FORWARDS_RESTRICTED You can't forward messages from a protected chat.
/// 403 CHAT_GUEST_SEND_FORBIDDEN You join the discussion group before commenting, see <a href="https://corefork.telegram.org/api/discussion#requiring-users-to-join-the-group">here »</a> for more info.
/// 400 CHAT_RESTRICTED You can't send messages in this chat, you were restricted.
/// 403 CHAT_SEND_AUDIOS_FORBIDDEN You can't send audio messages in this chat.
/// 403 CHAT_SEND_DOCS_FORBIDDEN You can't send documents in this chat.
/// 403 CHAT_SEND_GIFS_FORBIDDEN You can't send gifs in this chat.
/// 403 CHAT_SEND_MEDIA_FORBIDDEN You can't send media in this chat.
/// 403 CHAT_SEND_PHOTOS_FORBIDDEN You can't send photos in this chat.
/// 403 CHAT_SEND_PLAIN_FORBIDDEN You can't send non-media (text) messages in this chat.
/// 403 CHAT_SEND_POLL_FORBIDDEN You can't send polls in this chat.
/// 403 CHAT_SEND_ROUNDVIDEOS_FORBIDDEN You can't send round videos to this chat.
/// 403 CHAT_SEND_STICKERS_FORBIDDEN You can't send stickers in this chat.
/// 403 CHAT_SEND_VIDEOS_FORBIDDEN You can't send videos in this chat.
/// 403 CHAT_SEND_VOICES_FORBIDDEN You can't send voice recordings in this chat.
/// 403 CHAT_WRITE_FORBIDDEN You can't write in this chat.
/// 400 CURRENCY_TOTAL_AMOUNT_INVALID The total amount of all prices is invalid.
/// 400 DOCUMENT_INVALID The specified document is invalid.
/// 400 EFFECT_CHAT_INVALID  
/// 400 EFFECT_ID_INVALID The specified effect ID is invalid.
/// 400 EMOTICON_INVALID The specified emoji is invalid.
/// 400 ENTITY_BOUNDS_INVALID A specified <a href="https://corefork.telegram.org/api/entities#entity-length">entity offset or length</a> is invalid, see <a href="https://corefork.telegram.org/api/entities#entity-length">here »</a> for info on how to properly compute the entity offset/length.
/// 400 EXTENDED_MEDIA_AMOUNT_INVALID The specified <code>stars_amount</code> of the passed <a href="https://corefork.telegram.org/constructor/inputMediaPaidMedia">inputMediaPaidMedia</a> is invalid.
/// 400 EXTENDED_MEDIA_EMPTY  
/// 400 EXTENDED_MEDIA_INVALID The specified paid media is invalid.
/// 400 EXTERNAL_URL_INVALID External URL invalid.
/// 400 FILE_PARTS_INVALID The number of file parts is invalid.
/// 400 FILE_PART_LENGTH_INVALID The length of a file part is invalid.
/// 400 FILE_REFERENCE_EMPTY An empty <a href="https://corefork.telegram.org/api/file-references">file reference</a> was specified.
/// 400 FILE_REFERENCE_EXPIRED File reference expired, it must be refetched as described in <a href="https://corefork.telegram.org/api/file-references">the documentation</a>.
/// 400 GAME_BOT_INVALID Bots can't send another bot's game.
/// 400 IMAGE_PROCESS_FAILED Failure while processing image.
/// 400 INPUT_FILE_INVALID The specified <a href="https://corefork.telegram.org/type/InputFile">InputFile</a> is invalid.
/// 400 INPUT_USER_DEACTIVATED The specified user was deleted.
/// 400 INVOICE_PAYLOAD_INVALID The specified invoice payload is invalid.
/// 400 MD5_CHECKSUM_INVALID The MD5 checksums do not match.
/// 400 MEDIA_CAPTION_TOO_LONG The caption is too long.
/// 400 MEDIA_EMPTY The provided media object is invalid.
/// 400 MEDIA_INVALID Media invalid.
/// 400 MESSAGE_EMPTY The provided message is empty.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PAYMENT_PROVIDER_INVALID The specified payment provider is invalid.
/// 406 PEER_ID_INVALID The provided peer id is invalid.
/// 400 PHOTO_EXT_INVALID The extension of the photo is invalid.
/// 400 PHOTO_INVALID_DIMENSIONS The photo dimensions are invalid.
/// 400 PHOTO_SAVE_FILE_INVALID Internal issues, try again later.
/// 400 POLL_ANSWERS_INVALID Invalid poll answers were provided.
/// 400 POLL_ANSWER_INVALID One of the poll answers is not acceptable.
/// 400 POLL_OPTION_DUPLICATE Duplicate poll options provided.
/// 400 POLL_OPTION_INVALID Invalid poll option provided.
/// 400 POLL_QUESTION_INVALID One of the poll questions is not acceptable.
/// 403 PREMIUM_ACCOUNT_REQUIRED A premium account is required to execute this action.
/// 403 PRIVACY_PREMIUM_REQUIRED You need a <a href="https://corefork.telegram.org/api/premium">Telegram Premium subscription</a> to send a message to this user.
/// 400 QUICK_REPLIES_BOT_NOT_ALLOWED <a href="https://corefork.telegram.org/api/business#quick-reply-shortcuts">Quick replies</a> cannot be used by bots.
/// 400 QUICK_REPLIES_TOO_MUCH A maximum of <a href="https://corefork.telegram.org/api/config#quick-replies-limit">appConfig.<code>quick_replies_limit</code></a> shortcuts may be created, the limit was reached.
/// 400 QUIZ_CORRECT_ANSWERS_EMPTY No correct quiz answer was specified.
/// 400 QUIZ_CORRECT_ANSWERS_TOO_MUCH You specified too many correct answers in a quiz, quizzes can only have one right answer!
/// 400 QUIZ_CORRECT_ANSWER_INVALID An invalid value was provided to the correct_answers field.
/// 400 QUIZ_MULTIPLE_INVALID Quizzes can't have the multiple_choice flag set!
/// 500 RANDOM_ID_DUPLICATE You provided a random ID that was already used.
/// 400 REPLY_MARKUP_BUY_EMPTY Reply markup for buy button empty.
/// 400 REPLY_MARKUP_GAME_EMPTY A game message is being edited, but the newly provided keyboard doesn't have a keyboardButtonGame button.
/// 400 REPLY_MARKUP_INVALID The provided reply markup is invalid.
/// 400 REPLY_MARKUP_TOO_LONG The specified reply_markup is too long.
/// 400 REPLY_MESSAGES_TOO_MUCH Each shortcut can contain a maximum of <a href="https://corefork.telegram.org/api/config#quick-reply-messages-limit">appConfig.<code>quick_reply_messages_limit</code></a> messages, the limit was reached.
/// 400 REPLY_MESSAGE_ID_INVALID The specified reply-to message ID is invalid.
/// 400 REPLY_TO_MONOFORUM_PEER_INVALID The specified inputReplyToMonoForum.monoforum_peer_id is invalid.
/// 400 SCHEDULE_BOT_NOT_ALLOWED Bots cannot schedule messages.
/// 400 SCHEDULE_DATE_TOO_LATE You can't schedule a message this far in the future.
/// 400 SCHEDULE_TOO_MUCH There are too many scheduled messages.
/// 400 SEND_AS_PEER_INVALID You can't send messages as the specified peer.
/// 420 SLOWMODE_WAIT_%d Slowmode is enabled in this chat: wait %d seconds before sending another message to this chat.
/// 400 STARS_INVOICE_INVALID The specified Telegram Star invoice is invalid.
/// 400 STORY_ID_INVALID The specified story ID is invalid.
/// 400 SUBSCRIPTION_EXPORT_MISSING You cannot send a <a href="https://corefork.telegram.org/api/subscriptions#bot-subscriptions">bot subscription invoice</a> directly, you may only create invoice links using <a href="https://corefork.telegram.org/method/payments.exportInvoice">payments.exportInvoice</a>.
/// 400 SUGGESTED_POST_PEER_INVALID You cannot send suggested posts to non-<a href="https://corefork.telegram.org/api/monoforum">monoforum</a> peers.
/// 400 TERMS_URL_INVALID The specified <a href="https://corefork.telegram.org/constructor/invoice">invoice</a>.<code>terms_url</code> is invalid.
/// 400 TODO_ITEMS_EMPTY A checklist was specified, but no <a href="https://corefork.telegram.org/api/todo">checklist items</a> were passed.
/// 400 TODO_ITEM_DUPLICATE Duplicate <a href="https://corefork.telegram.org/api/todo">checklist items</a> detected.
/// 406 TOPIC_CLOSED This topic was closed, you can't send messages to it anymore.
/// 406 TOPIC_DELETED The specified topic was deleted.
/// 400 TTL_MEDIA_INVALID Invalid media Time To Live was provided.
/// 400 USER_BANNED_IN_CHANNEL You're banned from sending messages in supergroups/channels.
/// 403 USER_IS_BLOCKED You were blocked by this user.
/// 400 USER_IS_BOT Bots can't send messages to other bots.
/// 400 VIDEO_CONTENT_TYPE_INVALID The video's content type is invalid.
/// 400 VOICE_MESSAGES_FORBIDDEN This user's privacy settings forbid you from sending voice messages.
/// 400 WEBDOCUMENT_MIME_INVALID Invalid webdocument mime type provided.
/// 400 WEBPAGE_CURL_FAILED Failure while fetching the webpage with cURL.
/// 400 WEBPAGE_MEDIA_EMPTY Webpage media empty.
/// 400 WEBPAGE_NOT_FOUND A preview for the specified webpage <code>url</code> could not be generated.
/// 400 WEBPAGE_URL_INVALID The specified webpage <code>url</code> is invalid.
/// 400 YOU_BLOCKED_USER You blocked this user.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.sendMedia"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class SendMediaHandler(IMediaHelper mediaHelper, IMessageAppService messageAppService, IPeerHelper peerHelper, IRandomHelper randomHelper, ICommandBus commandBus, IPrivacyAppService privacyAppService, IQueryProcessor queryProcessor, IMongoDatabase mongoDatabase, IObjectMessageSender objectMessageSender, IIdGenerator idGenerator, IUserAppService userAppService, IMessageEffectAppService messageEffectAppService, IBotFatherBotService botFatherBotService, IMessageEntityService messageEntityService, MyTelegram.Messenger.Services.Gifs.ISentGifProcessor sentGifProcessor, MyTelegram.Messenger.Services.Stickers.ISentStickerProcessor sentStickerProcessor, MyTelegram.Messenger.Services.Stickers.IAttachedStickerRecorder attachedStickerRecorder, IFileReferenceHelper fileReferenceHelper, IPremiumLimitGuard premiumLimitGuard, IPremiumBotService premiumBotService, MyTelegram.Messenger.Services.Bots.IBotBroadcastLimiter botBroadcastLimiter, IPaidMediaService paidMediaService, IAccessHashHelper2 hashes, IPaidMessagesPolicyService? paidMessagesPolicyService = null, IBlockCacheAppService? blockCacheAppService = null, MyTelegram.Messenger.Services.Bots.IBotRequestedContactStore? botRequestedContactStore = null, IAppConfigHelper? appConfigHelper = null,
    ICountryHelper? countries = null) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSendMedia, MyTelegram.Schema.IUpdates>
{
    /// <summary>Official poll text fallbacks when AppConfig is unavailable.</summary>
    private const int PollQuestionMaxLength = 255;
    private const int PollAnswerMaxLength = 100;
    private const int PollSolutionMaxLength = 200;
    private const int PollCaptionMaxLength = 300;

    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestSendMedia obj)
    {
        // Before anything is validated or charged for: a reference this server did not issue cannot
        // resolve to media, and the client's own repair loop is waiting for this error.
        // See https://corefork.telegram.org/api/file-references
        InputMediaFileReferenceChecker.Check(fileReferenceHelper, obj.Media);

        // upload_max_fileparts_default / _premium: 2 GB, or 4 GB with Premium.
        // See https://corefork.telegram.org/api/premium#doubled-limits
        await premiumLimitGuard.EnsureUploadPartsAsync(input.UserId, obj.Media);

        if (obj.Media is TInputMediaPoll)
        {
            var pollCaptionMax = appConfigHelper?.GetInt32Value("poll_caption_length_max", PollCaptionMaxLength) ?? PollCaptionMaxLength;
            if (obj.Message != null && obj.Message.Length > pollCaptionMax)
            {
                RpcErrors.RpcErrors400.MediaCaptionTooLong.ThrowRpcError();
            }
        }
        else
        {
            await ValidateCaptionLengthAsync(input.UserId, obj.Message);
        }

        // Only voice notes are covered by privacyKeyVoiceMessages. This used to match any
        // TDocumentAttributeAudio, which also blocked ordinary music uploads.
        var needCheckAudioMessagePrivacy = VoiceMessageHelper.IsVoiceMedia(obj.Media);

        if (needCheckAudioMessagePrivacy && obj.Peer is TInputPeerUser inputPeerUser)
        {
            await privacyAppService.ApplyPrivacyAsync(input.UserId, inputPeerUser.UserId, (_) =>
            {
                //ThrowHelper.ThrowUserFriendlyException(RpcErrorMessages.ChatSendVoicesForbidden);
                RpcErrors.RpcErrors403.ChatSendVoicesForbidden.ThrowRpcError();
            }, [PrivacyType.VoiceMessages]);
        }

        var toPeer = peerHelper.GetPeer(obj.Peer, input.UserId);
        await messageAppService.CheckRecipientNotDeletedAsync(input.UserId, toPeer);
        // Item 22: same blocklist guard as SendMessageHandler. Without this, media
        // (photos / docs / voice / paid media) bypassed the block and still reached
        // the recipient. Throw matches the documented errors above (403 / 400).
        if (toPeer.PeerType == PeerType.User && toPeer.PeerId != input.UserId)
        {
            var blocks = blockCacheAppService ?? (mongoDatabase != null ? new BlockCacheAppService(mongoDatabase) : null);
            if (blocks != null)
            {
                if (await blocks.IsBlockedAsync(toPeer.PeerId, input.UserId))
                {
                    RpcErrors.RpcErrors403.UserIsBlocked.ThrowRpcError();
                }

                if (await blocks.IsBlockedAsync(input.UserId, toPeer.PeerId))
                {
                    RpcErrors.RpcErrors400.YouBlockedUser.ThrowRpcError();
                }
            }
        }

        var channelForMonoforum = toPeer.PeerType == PeerType.Channel
            ? await queryProcessor.ProcessAsync(new GetChannelByIdQuery(toPeer.PeerId))
            : null;
        var isMonoforum = channelForMonoforum?.IsMonoforum == true;
        var linkedBroadcastChannel = isMonoforum && obj.SuggestedPost != null
            ? await MonoforumAccessHelper.GetLinkedBroadcastChannelAsync(channelForMonoforum!, queryProcessor)
            : null;
        var sanitizedSuggestedPost = SuggestedPostHelper.ValidateAndSanitizeForSend(
            obj.SuggestedPost,
            channelForMonoforum,
            linkedBroadcastChannel,
            obj.ScheduleDate,
            CurrentDate,
            obj.QuickReplyShortcut != null,
            appConfigHelper);
        if (sanitizedSuggestedPost != null)
        {
            SuggestedPostHelper.ValidateInputMediaOrThrow(obj.Media);
        }

        int? topMsgId = null;
        Peer? savedPeerId = null;
        if (obj.ReplyTo is TInputReplyToMessage earlyReplyToMessage)
        {
            topMsgId = earlyReplyToMessage.TopMsgId;
            if (earlyReplyToMessage.MonoforumPeerId != null)
            {
                savedPeerId = await ResolveMonoforumSavedPeerAsync(input, toPeer, earlyReplyToMessage.MonoforumPeerId);
                topMsgId = null;
            }
        }
        else if (obj.ReplyTo is TInputReplyToMonoForum earlyMonoForumReply)
        {
            savedPeerId = await ResolveMonoforumSavedPeerAsync(input, toPeer, earlyMonoForumReply.MonoforumPeerId);
        }

        if (isMonoforum && savedPeerId != null)
        {
            await MonoforumAccessHelper.EnsureCanWriteTopicAsync(channelForMonoforum!, savedPeerId, input.UserId, queryProcessor);
        }

        await messageAppService.ValidateReplyToAsync(input.UserId, toPeer, obj.ReplyTo);

        IMessageMedia? prevalidatedStoryMedia = null;
        if (obj.Media is TInputMediaStory)
        {
            prevalidatedStoryMedia = await mediaHelper.SaveMediaAsync(obj.Media, input.UserId);
        }

        CreatePollCommand? pendingPoll = null;
        long? pollId = null;
        if (obj.Media is TInputMediaPoll inputMediaPoll)
        {
            if (isMonoforum)
            {
                RpcErrors.RpcErrors403.ChatSendPollForbidden.ThrowRpcError();
            }
            pollId = randomHelper.NextInt64();
            inputMediaPoll.Poll.Id = pollId.Value;
            pendingPoll = await PreparePollAsync(input, toPeer, inputMediaPoll);
        }

        if (obj.Media is TInputMediaTodo inputMediaTodo)
        {
            // Checklist creation is Premium-only, and they cannot be posted to broadcast channels
            // or to channel direct messages (monoforums) — see https://corefork.telegram.org/api/todo
            // and TDLib MessageContent.cpp (MessageContentType::ToDoList).
            await userAppService.CheckAccountPremiumStatusAsync(input.UserId);

            if (isMonoforum || channelForMonoforum?.Broadcast == true)
            {
                RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();
            }

            TodoListHelper.ValidateTodoList(inputMediaTodo.Todo, appConfigHelper);
        }

        if (obj.Media is TInputMediaInvoice inputMediaInvoice)
        {
            await ValidateInvoiceAsync(input.UserId, inputMediaInvoice);
        }

        var effect = await messageEffectAppService.ValidateEffectAsync(obj.Effect, input.UserId, toPeer.PeerType);
        long? paidMessageStars = null;
        if (toPeer.PeerType == PeerType.User && paidMessagesPolicyService != null)
        {
            paidMessageStars = await paidMessagesPolicyService.EnforceAndChargePrivateMessageAsync(
                input.UserId, toPeer.PeerId, obj.AllowPaidStars);
        }
        if (toPeer.PeerType == PeerType.Channel)
        {
            var (_, chargedStars) = await MonoforumCompatibilityHelper.TryChargeMonoforumMessageAsync(
                input, toPeer, savedPeerId, obj.AllowPaidStars, queryProcessor, mongoDatabase, objectMessageSender, appConfigHelper);
            paidMessageStars = chargedStars ?? paidMessageStars;
        }
        if (pendingPoll != null) await commandBus.PublishAsync(pendingPoll);

        var ownerPeerId = toPeer.PeerType == PeerType.Channel ? toPeer.PeerId : input.UserId;
        int? preallocatedMessageId = null;
        PreparedPaidMedia? preparedPaidMedia = null;
        IMessageMedia? media;
        if (obj.Media is TInputMediaPaidMedia inputPaidMedia)
        {
            preparedPaidMedia = await paidMediaService.PrepareForSendAsync(
                input,
                inputPaidMedia,
                toPeer,
                channelForMonoforum,
                ownerPeerId,
                async () => (int)await idGenerator.NextIdAsync(IdType.MessageId, ownerPeerId));
            media = preparedPaidMedia.PreviewMedia;
            preallocatedMessageId = preparedPaidMedia.Document.MsgId;
        }
        else
        {
            media = prevalidatedStoryMedia ?? await mediaHelper.SaveMediaAsync(obj.Media, input.UserId);
            if (media is TMessageMediaPoll sentPoll && pendingPoll != null)
                sentPoll.AttachedMedia = pendingPoll.AttachedMedia.ToTObject<IMessageMedia>();

            // An animation is converted to MPEG4 here if it is not one already, and the result is
            // added to the sender's saved GIFs — "Uploading a GIF will automatically add it to the
            // saved gifs list". See https://corefork.telegram.org/api/gifs#uploading-gifs
            media = await sentGifProcessor.ProcessAsync(input, media);

            // Stickers the client baked into the image are recorded here, so other users can find their
            // packs. See https://corefork.telegram.org/api/stickers#attached-stickers
            media = await attachedStickerRecorder.ProcessAsync(obj.Media, media);

            // A sticker sent from the panel moves its set to the front, when the client asked for it.
            // See https://corefork.telegram.org/api/stickers#recent-stickersets
            await sentStickerProcessor.ProcessAsync(input, media, obj.UpdateStickersetsOrder);

            if (obj.Media is TInputMediaInvoice)
            {
                // The server side half of the invoice is keyed by the sender's own copy of the
                // message, so its id has to exist before the message is dispatched.
                preallocatedMessageId = (int)await idGenerator.NextIdAsync(IdType.MessageId, ownerPeerId);
            }
        }

        // "For invoice messages, the message will also have a replyInlineMarkup keyboard attached to
        // it. The first button of the keyboard will always be a keyboardButtonBuy button."
        // https://corefork.telegram.org/api/payments#2-order-information
        var replyMarkup = obj.Media is TInputMediaInvoice
            ? BotInvoiceHelper.WithBuyButton(obj.ReplyMarkup)
            : obj.ReplyMarkup;

        // A dice carries no caption: TDLib's can_have_message_content_caption is false for it, and Android
        // clears the text itself before sending (SendMessagesHelper, caption = ""). A client that sends one
        // anyway has its text dropped rather than the whole send refused, matching how the API treats other
        // media it says it "ignores". See https://corefork.telegram.org/api/dice
        var message = obj.Message;
        var entities = obj.Entities;
        if (media is TMessageMediaDice)
        {
            message = string.Empty;
            entities = null;
        }

        var sendMessageInput = new SendMessageInput(input.ToRequestInfo(), input.UserId, peerHelper.GetPeer(obj.Peer, input.UserId), message, obj.RandomId, clearDraft: obj.ClearDraft, entities: entities, media: media, //replyToMsgId: replyToMsgId,
 inputReplyTo: obj.ReplyTo, sendMessageType: SendMessageType.Media, messageType: mediaHelper.GeMessageType(media), pollId: pollId, topMsgId: topMsgId, sendAs: peerHelper.GetPeer(obj.SendAs, input.UserId), effect: effect, inputQuickReplyShortcut: obj.QuickReplyShortcut, replyMarkup: replyMarkup, silent: obj.Silent, scheduleDate: obj.ScheduleDate, scheduleRepeatPeriod: obj.ScheduleRepeatPeriod, invertMedia: obj.InvertMedia, paidMessageStars: paidMessageStars, savedPeerId: savedPeerId, messageId: preallocatedMessageId, suggestedPost: sanitizedSuggestedPost, noForwards: obj.Noforwards);
        // Bots: the broadcast limit, and the paid messages over it (allow_paid_floodskip).
        await botBroadcastLimiter.CheckAsync(input.UserId, 1, obj.AllowPaidFloodskip);

        // Persist the PaidMediaDocument BEFORE dispatching the message saga so the query server
        // can immediately reveal the media for the sender and channel admins without racing MongoDB.
        if (preparedPaidMedia != null)
        {
            await paidMediaService.SaveDocumentAsync(preparedPaidMedia.Document);
        }

        try
        {
            await messageAppService.SendMessageAsync([sendMessageInput]);
        }
        catch
        {
            if (preparedPaidMedia != null)
            {
                await paidMediaService.DeleteDocumentAsync(preparedPaidMedia.Document.Id);
            }

            throw;
        }

        if (obj.Media is TInputMediaInvoice invoiceInput && preallocatedMessageId.HasValue)
        {
            await BotInvoiceHelper.SaveAsync(
                mongoDatabase,
                BotInvoiceHelper.Create(
                    invoiceInput,
                    botId: input.UserId,
                    ownerPeerId: ownerPeerId,
                    toPeerId: toPeer.PeerId,
                    msgId: preallocatedMessageId.Value));
        }

        // BotFather needs uploads too (web app photos and demo GIFs), not just text.
        if (toPeer.PeerType == PeerType.User && toPeer.PeerId == BotFatherBotService.BotUserId)
        {
            _ = Task.Run(() => botFatherBotService.HandleMediaAsync(input, input.UserId, media));
        }

        // @PremiumBot takes a gift recipient as a shared contact, as its instructions say.
        if (toPeer.PeerType == PeerType.User && toPeer.PeerId == PremiumBotService.BotUserId)
        {
            var contactUserId = (media as TMessageMediaContact)?.UserId ?? 0;
            _ = Task.Run(() => premiumBotService.HandleContactAsync(input, contactUserId));
        }

        // Mini App web_app_request_phone flow: after sharing own contact to a bot, telegram-web-app.js
        // immediately polls bots.invokeWebViewCustomMethod("getRequestedContact", {}).
        if (botRequestedContactStore != null &&
            toPeer.PeerType == PeerType.User &&
            media is TMessageMediaContact sharedContact)
        {
            var recipient = await userAppService.GetAsync((long?)toPeer.PeerId);
            if (recipient is { Bot: true })
            {
                var sender = await userAppService.GetAsync((long?)input.UserId);
                var isOwnContact = sharedContact.UserId == input.UserId ||
                    (sender != null && !string.IsNullOrEmpty(sender.PhoneNumber) &&
                     string.Equals(
                         new string((sharedContact.PhoneNumber ?? string.Empty).Where(char.IsDigit).ToArray()),
                         new string(sender.PhoneNumber.Where(char.IsDigit).ToArray()),
                         StringComparison.Ordinal));
                if (isOwnContact)
                {
                    var phone = !string.IsNullOrEmpty(sharedContact.PhoneNumber)
                        ? sharedContact.PhoneNumber
                        : sender?.PhoneNumber ?? string.Empty;
                    var firstName = !string.IsNullOrEmpty(sharedContact.FirstName)
                        ? sharedContact.FirstName
                        : sender?.FirstName ?? string.Empty;
                    var lastName = !string.IsNullOrEmpty(sharedContact.LastName)
                        ? sharedContact.LastName
                        : sender?.LastName;
                    await botRequestedContactStore.RecordAsync(
                        toPeer.PeerId, input.UserId, phone, firstName, lastName, CurrentDate);
                }
            }
        }

        return null!;
    }

    /// <summary>
    /// Guards the invoice fields the payment flow later depends on.
    /// </summary>
    /// <remarks>
    /// Only Telegram Stars invoices are accepted: this server has no per bot payment provider, so a
    /// fiat invoice would produce a payment form nothing can settle.
    /// </remarks>
    private async Task ValidateInvoiceAsync(long senderUserId, TInputMediaInvoice invoice)
    {
        var sender = await queryProcessor.ProcessAsync(new GetUserByIdQuery(senderUserId));
        if (sender == null || !sender.Bot)
        {
            RpcErrors.RpcErrors400.BotPaymentsDisabled.ThrowRpcError();
        }

        if (invoice.Invoice is not { } details || details.Prices is not { Count: > 0 })
        {
            RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();
            return;
        }

        if (details.Currency != BotInvoiceHelper.StarsCurrency ||
            BotInvoiceHelper.GetTotalAmount(details) <= 0)
        {
            RpcErrors.RpcErrors400.CurrencyTotalAmountInvalid.ThrowRpcError();
        }

        // "Subscription invoices may not be sent using messages.sendMedia, only exported to invoice
        // deep links using payments.exportInvoice."
        // See https://corefork.telegram.org/api/subscriptions#bot-subscriptions
        BotInvoiceHelper.EnsureNotSubscription(details);

        if (invoice.Payload.Length == 0)
        {
            RpcErrors.RpcErrors400.InvoicePayloadInvalid.ThrowRpcError();
        }
    }

    private async Task<Peer> ResolveMonoforumSavedPeerAsync(IRequestInput input, Peer toPeer, IInputPeer monoforumPeerId)
    {
        if (toPeer.PeerType != PeerType.Channel)
            RpcErrors.RpcErrors400.ReplyToMonoforumPeerInvalid.ThrowRpcError();

        var monoforum = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(toPeer.PeerId));
        if (monoforum == null || !monoforum.IsMonoforum)
            RpcErrors.RpcErrors400.ReplyToMonoforumPeerInvalid.ThrowRpcError();

        var savedPeer = peerHelper.GetPeer(monoforumPeerId, input.UserId);
        if (savedPeer is not { PeerType: PeerType.User })
            RpcErrors.RpcErrors400.ReplyToMonoforumPeerInvalid.ThrowRpcError();

        return savedPeer;
    }

    /// <summary>
    /// A caption is limited by <c>caption_length_limit_default</c> / <c>caption_length_limit_premium</c>.
    /// The sender is only looked up when the caption is past the non-premium limit, so the common
    /// case costs nothing.
    /// </summary>
    private async Task ValidateCaptionLengthAsync(long userId, string? caption)
    {
        var fastCaptionLimit = MessageLengthHelper.GetFastPathCaptionLimit(appConfigHelper);
        if (caption == null || caption.Length <= fastCaptionLimit)
        {
            return;
        }

        var sender = await userAppService.GetAsync(userId);
        MessageLengthHelper.ValidateCaption(caption, sender?.Premium ?? false, appConfigHelper);
    }

    private async Task<CreatePollCommand> PreparePollAsync(IRequestInput input, Peer toPeer, TInputMediaPoll inputMediaPoll)
    {
        var poll = inputMediaPoll.Poll;
        var tPoll = poll as TPoll;
        if (tPoll?.SubscribersOnly == true && toPeer.PeerType != PeerType.Channel)
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        if (tPoll?.CountriesIso2 is { } codes)
        {
            var limit = appConfigHelper?.GetInt32Value("poll_countries_max", 12) ?? 12;
            if (codes.Count > limit) GiveawayExtraRpcErrors.CountriesTooMuch.ThrowRpcError();
            var valid = countries?.GetAllCountryList().Select(c => c.Iso2).ToHashSet(StringComparer.Ordinal);
            if (codes.Count == 0 || codes.Distinct().Count() != codes.Count ||
                codes.Any(code => code is not { Length: 2 } || code == "FT" || valid?.Contains(code) != true))
                GiveawayExtraRpcErrors.CountryInvalid.ThrowRpcError();
        }
        var questionMax = appConfigHelper?.GetInt32Value("poll_question_length_max", PollQuestionMaxLength) ?? PollQuestionMaxLength;
        var answerMax = appConfigHelper?.GetInt32Value("poll_answer_length_max", PollAnswerMaxLength) ?? PollAnswerMaxLength;
        var solutionMax = appConfigHelper?.GetInt32Value("poll_solution_length_max", PollSolutionMaxLength) ?? PollSolutionMaxLength;
        var answersMax = appConfigHelper?.GetInt32Value("poll_answers_max", MyTelegramConsts.MaxVoteOptions) ?? MyTelegramConsts.MaxVoteOptions;
        var closePeriodMax = appConfigHelper?.GetInt32Value("poll_close_period_max", MyTelegramConsts.MaxPollClosePeriod) ?? MyTelegramConsts.MaxPollClosePeriod;

        if (poll.Question?.Text == null || poll.Question.Text.Length > questionMax)
        {
            RpcErrors.RpcErrors400.PollQuestionInvalid.ThrowRpcError();
        }

        if (poll.Answers == null || poll.Answers.Count == 0 ||
            poll.Answers.Any(p => p.Text?.Text == null || p.Text.Text.Length > answerMax))
        {
            RpcErrors.RpcErrors400.PollAnswersInvalid.ThrowRpcError();
        }

        if (poll.Answers.Count > answersMax)
        {
            RpcErrors.RpcErrors400.OptionsTooMuch.ThrowRpcError();
        }

        if (inputMediaPoll.Solution != null && inputMediaPoll.Solution.Length > solutionMax)
        {
            RpcErrors.RpcErrors400.PollOptionInvalid.ThrowRpcError();
        }

        // Poll texts are never autolinked by the server, but they do carry styled entities, so they
        // have to be validated and legally nested like any other text.
        // See https://corefork.telegram.org/api/entities
        var solutionEntities = messageEntityService.ValidateAndNormalize(
            inputMediaPoll.Solution, inputMediaPoll.SolutionEntities);
        if (solutionEntities == null && !string.IsNullOrEmpty(inputMediaPoll.Solution))
        {
            solutionEntities = [];
        }

        var questionEntities = messageEntityService.ValidateAndNormalize(
            poll.Question.Text, poll.Question.Entities);
        foreach (var answer in poll.Answers)
        {
            answer.Text.Entities = messageEntityService.ValidateAndNormalize(answer.Text.Text, answer.Text.Entities)
                                   ?? [];
        }

        // close_period is relative ("close 30s from now"), close_date is absolute. Store an
        // absolute deadline either way so the auto-close service has a single field to scan.
        var closeDate = poll.CloseDate;
        if (poll.ClosePeriod.HasValue)
        {
            if (closeDate.HasValue || poll.ClosePeriod < MyTelegramConsts.MinPollClosePeriod || poll.ClosePeriod > closePeriodMax)
                RpcErrors.RpcErrors400.PollOptionInvalid.ThrowRpcError();
            closeDate = CurrentDate + poll.ClosePeriod.Value;
        }
        else if (closeDate.HasValue)
        {
            var delta = closeDate.Value - CurrentDate;
            if (delta < MyTelegramConsts.MinPollClosePeriod || delta > closePeriodMax)
            {
                RpcErrors.RpcErrors400.PollOptionInvalid.ThrowRpcError();
            }
        }

        if (!poll.Quiz && inputMediaPoll.SolutionMedia != null)
            RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();

        var answers = new List<PollAnswer>();
        var outputAnswers = new TVector<IPollAnswer>();
        foreach (var answer in poll.Answers)
        {
            var attachment = await PollMediaResolver.ResolveAsync(input, (answer as TInputPollAnswer)?.Media, mediaHelper, hashes);
            var option = answers.Count.ToString();
            answers.Add(new PollAnswer(answer.Text.Text, option, answer.Text.Entities.ToBytes(), Media: attachment.ToBytes()));
            outputAnswers.Add(new TPollAnswer { Text = answer.Text, Option = option, Media = attachment });
        }
        // Store only server-issued options and resolved media, never client input file handles.
        poll.Answers = outputAnswers;
        var attached = await PollMediaResolver.ResolveAsync(input, inputMediaPoll.AttachedMedia, mediaHelper, hashes);
        var solution = await PollMediaResolver.ResolveAsync(input, inputMediaPoll.SolutionMedia, mediaHelper, hashes);
        return new CreatePollCommand(PollId.Create(poll.Id), toPeer, poll.Id, poll.MultipleChoice, poll.Quiz, poll.PublicVoters,
            poll.Question.Text, answers, inputMediaPoll.CorrectAnswers?.Select(p => p.ToString()).ToList(),
            inputMediaPoll.Solution, solutionEntities, questionEntities, input.UserId,
            poll.ClosePeriod,
            closeDate,
            tPoll?.OpenAnswers ?? false,
            tPoll?.RevotingDisabled ?? false,
            tPoll?.ShuffleAnswers ?? false,
            tPoll?.HideResultsUntilClose ?? false,
            answersMax,
            closePeriodMax, attached.ToBytes(), solution.ToBytes(),
            tPoll?.SubscribersOnly ?? false, tPoll?.CountriesIso2?.ToArray());
    }
}
