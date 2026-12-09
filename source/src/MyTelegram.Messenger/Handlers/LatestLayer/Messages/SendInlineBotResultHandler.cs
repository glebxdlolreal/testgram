using MongoDB.Bson;
using MongoDB.Driver;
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
    IInlineBotMessageStore? inlineBotMessageStore = null,
    IOptions<MyTelegramMessengerServerOptions>? serverOptions = null) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSendInlineBotResult, MyTelegram.Schema.IUpdates>
{
    private const string ResultsCollection = "inline_bot_results";

    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestSendInlineBotResult obj)
    {
        if (obj.QueryId == 0)
        {
            RpcErrors.RpcErrors400.QueryIdEmpty.ThrowRpcError();
        }

        if (string.IsNullOrEmpty(obj.Id))
        {
            RpcErrors.RpcErrors400.ResultIdEmpty.ThrowRpcError();
        }

        var stored = await mongoDatabase.GetCollection<BsonDocument>(ResultsCollection)
            .Find(Builders<BsonDocument>.Filter.Eq("query_id", obj.QueryId))
            .FirstOrDefaultAsync();

        if (stored == null)
        {
            RpcErrors.RpcErrors400.InlineResultExpired.ThrowRpcError();
        }

        var expiresAt = GetInt32(stored!, "expires_at");
        if (expiresAt > 0 && expiresAt < DateTime.UtcNow.ToTimestamp())
        {
            await mongoDatabase.GetCollection<BsonDocument>(ResultsCollection)
                .DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("query_id", obj.QueryId));
            RpcErrors.RpcErrors400.InlineResultExpired.ThrowRpcError();
        }

        var inputResults = ReadObject<TVector<IInputBotInlineResult>>(stored!, "input_results");
        var selected = FindResult(inputResults, obj.Id);
        if (selected == null)
        {
            RpcErrors.RpcErrors400.ResultIdInvalid.ThrowRpcError();
        }

        var botId = GetInt64(stored!, "bot_id");
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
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
        var sendMessage = InlineResultConverter.ToBotInlineMessage(GetSendMessage(selected!));

        // The media the result stands for (document, photo, Tenor GIF, geo, venue, or contact).
        var media = await mediaResolver.ResolveSendMediaAsync(input.UserId, selected!, input.Layer);
        var messageText = media is TMessageMediaGeo or TMessageMediaGeoLive or TMessageMediaVenue or TMessageMediaContact
            ? string.Empty
            : InlineResultConverter.GetMessageText(sendMessage);
        var entities = InlineResultConverter.GetMessageEntities(sendMessage);
        var replyMarkup = InlineResultConverter.GetReplyMarkup(sendMessage);

        // Route onto the command server so message IDs are allocated from the command server's HiLo block
        // without colliding, ViaBotId is persisted, and MessageDomainEventHandler sends the real TUpdates
        // RPC reply back to the caller.
        await eventBus.PublishAsync(new SendWebViewMessageCommandEvent(
            input.UserId,
            input.PermAuthKeyId,
            input.Layer,
            peer,
            messageText,
            obj.RandomId != 0 ? obj.RandomId : Random.Shared.NextInt64(),
            media == null ? SendMessageType.Text : SendMessageType.Media,
            media == null ? MessageType.Text : mediaHelper.GeMessageType(media),
            EntitiesBytes: entities?.ToBytes(),
            MediaBytes: media?.ToBytes(),
            ReplyMarkupBytes: replyMarkup?.ToBytes(),
            InputReplyToBytes: obj.ReplyTo?.ToBytes(),
            ClearDraft: obj.ClearDraft,
            Silent: obj.Silent,
            ScheduleDate: obj.ScheduleDate,
            ViaBotId: botId > 0 ? botId : null,
            ReplyRequestInfo: input.ToRequestInfo()));

        // A GIF the user picked from search is added to their saved GIFs, the same as sending one from
        // the panel. See https://corefork.telegram.org/api/gifs#saved-gifs
        await sentGifProcessor.ProcessAsync(input, media);

        var query = stored!.TryGetValue("query", out var queryValue) && queryValue.IsString
            ? queryValue.AsString
            : string.Empty;

        // Tell the bot which result the user picked, so it can track usage / edit it later.
        if (botId > 0)
        {
            TInputBotInlineMessageID64? inlineMsgId = null;
            if (inlineBotMessageStore != null)
            {
                var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;
                var dcId = serverOptions?.Value?.ThisDcId is > 0 and var configuredDcId ? configuredDcId : 2;
                inlineMsgId = await inlineBotMessageStore.RegisterAsync(
                    botId,
                    ownerPeerId,
                    peer.PeerType,
                    peer.PeerId,
                    messageId: 0,
                    input.UserId,
                    CurrentDate,
                    dcId);
            }

            await botUpdatesSender.PushUpdateToBotAsync(botId, new TUpdateBotInlineSend
            {
                UserId = input.UserId,
                Query = query,
                Id = obj.Id,
                MsgId = inlineMsgId
            });

            // Picking a result is what topPeerCategoryBotsInline ranks — the inline query itself is not,
            // since a client fires one per keystroke. See https://corefork.telegram.org/api/top-rating
            await topPeerUsageRecorder.RecordAsync(input.UserId, TopPeerCategory.BotsInline, PeerType.User, botId);
        }

        // The RPC result (TUpdates with TUpdateMessageID + TUpdateNewMessage) is replied by
        // MessageDomainEventHandler once the command server finishes the saga.
        return null!;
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
        if (channelReadModel == null ||
            channelReadModel.CreatorId == userId ||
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

    private static IInputBotInlineResult? FindResult(TVector<IInputBotInlineResult>? results, string id)
    {
        if (results == null)
        {
            return null;
        }

        foreach (var result in results)
        {
            var resultId = result switch
            {
                TInputBotInlineResult r => r.Id,
                TInputBotInlineResultPhoto r => r.Id,
                TInputBotInlineResultDocument r => r.Id,
                TInputBotInlineResultGame r => r.Id,
                _ => null
            };

            if (resultId == id)
            {
                return result;
            }
        }

        return null;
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
