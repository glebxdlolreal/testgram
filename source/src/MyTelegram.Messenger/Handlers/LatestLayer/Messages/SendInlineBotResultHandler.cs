using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Send a result obtained using <a href="https://corefork.telegram.org/method/messages.getInlineBotResults">messages.getInlineBotResults</a>
/// or <a href="https://corefork.telegram.org/method/messages.getPreparedInlineMessage">messages.getPreparedInlineMessage</a>.
/// Possible errors
/// Code Type Description
/// 400 INLINE_RESULT_EXPIRED The inline query expired.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 QUERY_ID_EMPTY The query ID is empty.
/// 400 RESULT_ID_EMPTY Result ID empty.
/// 400 RESULT_ID_INVALID One of the specified result IDs is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.sendInlineBotResult"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SendInlineBotResultHandler(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IMediaHelper mediaHelper,
    MyTelegram.Messenger.Services.Gifs.IInlineResultMediaResolver mediaResolver,
    MyTelegram.Messenger.Services.Gifs.ISentGifProcessor sentGifProcessor,
    IBotUpdatesSender botUpdatesSender,
    ITopPeerUsageRecorder topPeerUsageRecorder,
    IChannelAppService channelAppService,
    IUserAppService userAppService,
    IQueryProcessor queryProcessor,
    IBoostService boostService,
    IBlockCacheAppService blockCacheAppService,
    IEventBus eventBus,
    IRichMessageService richMessages,
    IAccessHashHelper2 hashes,
    IFromMessagePeerResolver contexts,
    IInlineBotMessageStore inlineBotMessageStore,
    IOptions<MyTelegramMessengerServerOptions>? serverOptions = null,
    IMessageAppService? messageAppService = null) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSendInlineBotResult, MyTelegram.Schema.IUpdates>
{
    private const string ResultsCollection = "inline_bot_results";

    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestSendInlineBotResult obj)
    {
        if (obj.RandomId == 0)
            RpcErrors.RpcErrors400.RandomIdEmpty.ThrowRpcError();

        if (obj.QueryId == 0)
        {
            RpcErrors.RpcErrors400.QueryIdEmpty.ThrowRpcError();
        }

        if (string.IsNullOrEmpty(obj.Id))
        {
            RpcErrors.RpcErrors400.ResultIdEmpty.ThrowRpcError();
        }

        var stored = await mongoDatabase.GetCollection<BsonDocument>(ResultsCollection)
            .Find(new BsonDocument { ["query_id"] = obj.QueryId, ["user_id"] = input.UserId })
            .FirstOrDefaultAsync();

        if (stored == null)
        {
            RpcErrors.RpcErrors400.InlineResultExpired.ThrowRpcError();
        }

        var expiresAt = GetInt32(stored!, "expires_at");
        if (expiresAt > 0 && expiresAt < DateTime.UtcNow.ToTimestamp())
        {
            await mongoDatabase.GetCollection<BsonDocument>(ResultsCollection)
                .DeleteOneAsync(new BsonDocument("_id", stored!["_id"]));
            RpcErrors.RpcErrors400.InlineResultExpired.ThrowRpcError();
        }

        var inputResults = ReadObject<TVector<IInputBotInlineResult>>(stored!, "input_results");
        var selected = inputResults?.FirstOrDefault(r => r.Id == obj.Id);
        if (selected == null)
        {
            RpcErrors.RpcErrors400.ResultIdInvalid.ThrowRpcError();
        }

        var botId = GetInt64(stored!, "bot_id");
        await BotCommunication.CheckAccessAsync(mongoDatabase, botId, input.UserId);
        var peer = await AiMessageAccess.ResolvePeerAsync(input, obj.Peer, peerHelper, hashes, contexts);
        if (peer.PeerType == PeerType.User && peer.PeerId != input.UserId)
        {
            if (await blockCacheAppService.IsBlockedAsync(peer.PeerId, input.UserId))
            {
                RpcErrors.RpcErrors403.UserIsBlocked.ThrowRpcError();
            }

            if (await blockCacheAppService.IsBlockedAsync(input.UserId, peer.PeerId))
            {
                RpcErrors.RpcErrors400.YouBlockedUser.ThrowRpcError();
            }
        }

        var allowedPeerTypes = ReadObject<TVector<IInlineQueryPeerType>>(stored!, "peer_types");
        if (allowedPeerTypes is { Count: > 0 })
        {
            await CheckPeerTypesAllowedAsync(input.UserId, botId, peer, allowedPeerTypes);
        }

        await CheckSendInlineRightAsync(input.UserId, peer);
        var shortcut = obj.QuickReplyShortcut;
        if (shortcut != null && (peer.PeerType is not (PeerType.User or PeerType.Self) || peer.PeerId != input.UserId))
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();

        Peer? sendAs = null;
        if (obj.SendAs != null)
        {
            sendAs = await AiMessageAccess.ResolvePeerAsync(input, obj.SendAs, peerHelper, hashes, contexts);
            if (peer.PeerType != PeerType.Channel && sendAs.PeerType is PeerType.User or PeerType.Self && sendAs.PeerId == input.UserId)
                sendAs = null;
            else
                await messageAppService!.CheckSendAsAsync(input.UserId, peer, sendAs);
        }

        var savedPeer = await ResolveSavedPeerAsync(input, peer, obj.ReplyTo);
        if (obj.ReplyTo != null)
            await messageAppService!.ValidateReplyToAsync(input.UserId, peer, obj.ReplyTo);
        var hideVia = obj.HideVia && await CanHideViaAsync(botId);
        var convertedPreview = ReadObject<TVector<IBotInlineResult>>(stored!, "results")?
            .FirstOrDefault(r => r.Id == obj.Id)?.SendMessage;
        TRichMessage? resolved = convertedPreview is TBotInlineMessageRichMessage { RichMessage: TRichMessage body }
            ? body : null;
        if (selected!.SendMessage is TInputBotInlineMessageRichMessage && resolved == null)
            throw RichMarkup.Invalid();
        if (peer.PeerType == PeerType.Channel && obj.ReplyTo is TInputReplyToMessage)
        {
            var channel = await channelAppService.GetAsync((long?)peer.PeerId);
            await Helpers.ForumTopicHelper.ResolveTopicForSendAsync(mongoDatabase, queryProcessor, channel, obj.ReplyTo, input.UserId);
        }

        var (messageText, entities, replyMarkup, media, richMessage) = await InlineResultConverter.ResolveSendAsync(
            input, botId, selected, richMessages, mediaResolver, mediaHelper, convertedPreview);
        if (media is TMessageMediaWidget widget)
            widget.BackgroundQuery = widget.CanQuery && peer.PeerType == PeerType.User &&
                                     peer.PeerId != input.UserId && peer.PeerId != botId;
        await sentGifProcessor.PrepareAsync(input, media);
        var notify = botId > 0 && await InlineFeedback.ShouldNotifyAsync(mongoDatabase, botId);
        TInputBotInlineMessageID64? inlineMsgId = null;
        if (shortcut != null)
        {
            notify = false;
        }
        else if (botId > 0 && (replyMarkup is TReplyInlineMarkup || media is TMessageMediaWidget))
        {
            var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;
            var dcId = serverOptions?.Value.ThisDcId ?? 2;
            inlineMsgId = await inlineBotMessageStore.RegisterAsync(botId, ownerPeerId, peer.PeerType, peer.PeerId,
                InlineBotMessageStore.PendingInline, input.UserId, CurrentDate, dcId);
        }

        // Route onto the command server so message IDs are allocated from the command server's HiLo block
        // without colliding, ViaBotId is persisted, and MessageDomainEventHandler sends the real TUpdates
        // RPC reply back to the caller.
        await eventBus.PublishAsync(new SendWebViewMessageCommandEvent(
            input.UserId,
            input.PermAuthKeyId,
            input.Layer,
            peer,
            messageText,
            obj.RandomId,
            media == null ? SendMessageType.Text : SendMessageType.Media,
            media == null ? MessageType.Text : mediaHelper.GeMessageType(media),
            EntitiesBytes: entities?.ToBytes(),
            MediaBytes: media?.ToBytes(),
            ReplyMarkupBytes: replyMarkup?.ToBytes(),
            InputReplyToBytes: obj.ReplyTo?.ToBytes(),
            ClearDraft: shortcut == null && obj.ClearDraft,
            Silent: obj.Silent,
            ScheduleDate: shortcut == null ? obj.ScheduleDate : null,
            SendAs: sendAs,
            ViaBotId: botId > 0 && !hideVia ? botId : null,
            InlineOptions: new InlineSendOptions(obj.AllowPaidStars ?? 0, shortcut?.ToBytes(), savedPeer?.PeerId,
                selected.SendMessage is TInputBotInlineMessageWidget { InvertMedia: true } or
                    TInputBotInlineMessageWidgetId { InvertMedia: true }),
            ReplyRequestInfo: input.ToRequestInfo(), BotInlineId: inlineMsgId?.Id, RichMessage: richMessage));

        if (notify)
        {
            var query = stored!.TryGetValue("query", out var queryValue) && queryValue.IsString
                ? queryValue.AsString : string.Empty;
            await botUpdatesSender.PushUpdateToBotAsync(botId, new TUpdateBotInlineSend
            {
                UserId = input.UserId,
                Query = query,
                Id = obj.Id,
                MsgId = inlineMsgId
            });
        }

        // Ranking counts every selection, independently of the bot's feedback sample.
        if (shortcut == null && botId > 0)
            await topPeerUsageRecorder.RecordAsync(input.UserId, TopPeerCategory.BotsInline, PeerType.User, botId);

        // The RPC result (TUpdates with TUpdateMessageID + TUpdateNewMessage) is replied by
        // MessageDomainEventHandler once the command server finishes the saga.
        return null!;
    }

    private async Task<bool> CanHideViaAsync(long botId)
    {
        if (botId == MyTelegramConsts.GifSearchBotUserId) return true;
        if (botId <= 0) return false;
        var bot = await userAppService.GetAsync((long?)botId);
        return bot?.Bot == true && (IsSearchBot(bot.UserName) ||
            bot.Usernames?.Any(u => u.Active && IsSearchBot(u.Username)) == true);
    }

    private static bool IsSearchBot(string? username) =>
        string.Equals(username, MyTelegramConsts.GifSearchUsername, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(username, MyTelegramConsts.VenueSearchUsername, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(username, MyTelegramConsts.ImgSearchUsername, StringComparison.OrdinalIgnoreCase);

    private async Task<Peer?> ResolveSavedPeerAsync(IRequestInput input, Peer peer, IInputReplyTo? replyTo)
    {
        var raw = replyTo switch
        {
            TInputReplyToMonoForum mono => mono.MonoforumPeerId,
            TInputReplyToMessage message => message.MonoforumPeerId,
            _ => null
        };
        if (raw == null) return null;
        var channel = peer.PeerType == PeerType.Channel ? await channelAppService.GetAsync((long?)peer.PeerId) : null;
        var savedPeer = await AiMessageAccess.ResolvePeerAsync(input, raw, peerHelper, hashes, contexts);
        if (channel?.IsMonoforum != true || savedPeer.PeerType is not (PeerType.User or PeerType.Self))
            RpcErrors.RpcErrors400.ReplyToMonoforumPeerInvalid.ThrowRpcError();
        savedPeer = new Peer(PeerType.User, savedPeer.PeerId);
        await MonoforumAccessHelper.EnsureCanWriteTopicAsync(channel!, savedPeer, input.UserId, channelAppService);
        return savedPeer;
    }

    private async Task CheckPeerTypesAllowedAsync(long userId, long botId, Peer peer,
        TVector<IInlineQueryPeerType> allowedPeerTypes)
    {
        var allowed = false;
        switch (peer.PeerType)
        {
            case PeerType.Self:
                allowed = allowedPeerTypes.OfType<TInlineQueryPeerTypePM>().Any();
                break;

            case PeerType.User:
            {
                if (peer.PeerId == userId)
                {
                    allowed = allowedPeerTypes.OfType<TInlineQueryPeerTypePM>().Any();
                }
                else
                {
                    var targetUser = await userAppService.GetAsync((long?)peer.PeerId);
                    var isBot = targetUser?.Bot == true;
                    if (isBot)
                    {
                        allowed = allowedPeerTypes.OfType<TInlineQueryPeerTypeBotPM>().Any() ||
                                  (peer.PeerId == botId && allowedPeerTypes.OfType<TInlineQueryPeerTypeSameBotPM>().Any());
                    }
                    else
                    {
                        allowed = allowedPeerTypes.OfType<TInlineQueryPeerTypePM>().Any();
                    }
                }
                break;
            }

            case PeerType.Chat:
                allowed = allowedPeerTypes.OfType<TInlineQueryPeerTypeChat>().Any();
                break;

            case PeerType.Channel:
            {
                var channel = await channelAppService.GetAsync((long?)peer.PeerId);
                if (channel != null)
                {
                    allowed = channel.Broadcast
                        ? allowedPeerTypes.OfType<TInlineQueryPeerTypeBroadcast>().Any()
                        : allowedPeerTypes.OfType<TInlineQueryPeerTypeMegagroup>().Any();
                }
                break;
            }
        }

        if (!allowed)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }
    }

    /// <summary>
    /// The <c>send_inline</c> banned right forbids posting the result of an inline query in a group.
    /// Admins and the owner are exempt, like with every other restriction.
    /// See https://corefork.telegram.org/api/rights
    /// </summary>
    private async Task CheckSendInlineRightAsync(long userId, Peer peer)
    {
        if (peer.PeerType != PeerType.Channel)
        {
            return;
        }

        var channelReadModel = await channelAppService.GetAsync(peer.PeerId);
        if (channelReadModel == null) RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        if (channelReadModel!.CreatorId == userId ||
            channelReadModel.AdminList.Any(p => p.UserId == userId))
        {
            return;
        }

        var hasUnrestrictBoosts = !channelReadModel.Broadcast && !channelReadModel.IsMonoforum
            && await boostService.HasUnrestrictBoostsAsync(channelReadModel, userId);

        if (!hasUnrestrictBoosts)
        {
            var defaultBannedRights = channelReadModel.DefaultBannedRights ?? ChatBannedRights.CreateDefaultBannedRights();
            if (defaultBannedRights.SendInline)
            {
                RpcErrors.RpcErrors403.ChatSendInlineForbidden.ThrowRpcError();
            }
        }

        var channelMemberReadModel =
            await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(peer.PeerId, userId));
        var memberBannedRights =
            Helpers.BannedRightsHelper.GetEffectiveBannedRights(channelMemberReadModel, CurrentDate);
        if (memberBannedRights?.SendInline == true)
        {
            RpcErrors.RpcErrors403.ChatSendInlineForbidden.ThrowRpcError();
        }
    }

    private static T? ReadObject<T>(BsonDocument doc, string name) where T : class, IObject
    {
        if (!doc.TryGetValue(name, out var value) || value.BsonType != BsonType.Binary)
        {
            return null;
        }

        var bytes = value.AsBsonBinaryData.Bytes;
        if (bytes.Length == 0)
        {
            return null;
        }

        var buffer = new ReadOnlyMemory<byte>(bytes);
        return buffer.Read<T>();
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
