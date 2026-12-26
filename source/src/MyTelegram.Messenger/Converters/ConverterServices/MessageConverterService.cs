using System.Buffers.Binary;
using System.Text;
using MongoDB.Bson;
using MyTelegram.Domain.Aggregates.Dialog;
using MyTelegram.Messenger.Services.Stickers;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.Mentions;
using MyTelegram.Messenger.Services.PaidMedia;

namespace MyTelegram.Messenger.Converters.ConverterServices;

public class MessageConverterService(
    IMessageMediaResponseService messageMediaResponseService,
    ILayeredService<IMessageConverter> messageLayeredService,
    ILayeredService<IMessageServiceConverter> messageServiceLayeredService,
    ILayeredService<IMessageFwdHeaderConverter> messageFwdHeaderLayeredService,
    ILayeredService<IPollConverter> pollLayeredService,
    IDataEncryptionHelper dataEncryptionHelper,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    IMongoDatabase mongoDatabase,
    ILogger<MessageConverterService> logger,
    IAppConfigHelper? appConfigHelper = null
) : IMessageConverterService, ITransientDependency
{
    public IMessage ToMessage(
        long selfUserId,
        IMessageReadModel readModel,
        IPollReadModel? pollReadModel = null,
        List<string>? chosenOptions = null,
        List<IUserReactionReadModel>? userReactionReadModels = null
    )
    {
        IMessageMedia? media = null;
        if (pollReadModel != null)
        {
            var results = pollLayeredService.GetConverter(Layers.LayerLatest)
                .ToPollResults(pollReadModel, chosenOptions, selfUserId: selfUserId);
            if (pollReadModel.PublicVoters && pollReadModel.CreatorUserId == selfUserId && results is TPollResults personal)
                personal.HasUnreadVotes = LoadUnreadPolls(selfUserId, [readModel]).Contains((readModel.ToPeerId, readModel.MessageId));
            media = new TMessageMediaPoll
            {
                AttachedMedia = pollReadModel.AttachedMedia.ToTObject<IMessageMedia>(),
                Poll = pollLayeredService.GetConverter(Layers.LayerLatest).ToPoll(pollReadModel, selfUserId),
                Results = results,
            };
        }

        var message = ToMessage(selfUserId, readModel, media, userReactionReadModels);
        if (message is TMessageService { Action: TMessageActionStarGiftUnique })
            GiftMessageCraftAvailability.ApplyAsync(mongoDatabase, [message]).GetAwaiter().GetResult();
        return message;
    }

    private IMessage ToMessage(
        long selfUserId,
        IMessageReadModel readModel,
        IMessageMedia? pollMedia = null,
        IReadOnlyCollection<IUserReactionReadModel>? userReactionReadModels = null,
        IReadOnlyDictionary<string, IFactCheck>? factChecks = null,
        IReadOnlyDictionary<string, int>? threadReadMaxIds = null,
        IReadOnlyDictionary<string, string>? fromRanks = null,
        IReadOnlyDictionary<string, MentionReadStateDocument>? mentionReadStates = null,
        IReadOnlyDictionary<string, PaidMediaDocument>? paidMediaDocs = null,
        IReadOnlySet<long>? adminChannelIds = null,
        ReactionReadDates? reactionReadDates = null
    )
    {
        factChecks ??= LoadFactChecks(selfUserId, [readModel]);
        threadReadMaxIds ??= LoadThreadReadMaxIds(selfUserId, [readModel]);
        fromRanks ??= LoadFromRanks(ToFromRankKeys([readModel]));
        mentionReadStates ??= LoadMentionReadStates(selfUserId, [readModel]);
        var fromId = new Peer(PeerType.User, readModel.SenderPeerId).ToPeer();
        switch (readModel.SendMessageType)
        {
            case SendMessageType.MessageService:
                {
                    var m = messageServiceLayeredService.GetConverter(Layers.LayerLatest).ToMessage(readModel);
                    var noForwardsExpirePeriod = appConfigHelper?.GetInt32Value(
                        "no_forwards_request_expire_period",
                        MyTelegramConsts.NoForwardsRequestExpirePeriod) ?? MyTelegramConsts.NoForwardsRequestExpirePeriod;
                    if (m.Action is TMessageActionNoForwardsRequest { Expired: false } req &&
                        DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= readModel.Date + noForwardsExpirePeriod)
                    {
                        m.Action = new TMessageActionNoForwardsRequest
                        {
                            Expired = true,
                            PrevValue = req.PrevValue,
                            NewValue = req.NewValue
                        };
                    }
                    if (readModel.ToPeerType == PeerType.Channel)
                    {
                        if (
                            (readModel.Post && readModel.MessageActionType != MessageActionType.BoostApply)
                            || readModel.MessageActionType == MessageActionType.ChannelCreate
                            || readModel.MessageActionType == MessageActionType.SetMessagesTtl
                            || readModel.MessageActionType == MessageActionType.PaidMessagesPriceUpdated
                        )
                        {
                            fromId = null;
                        }
                    }
                    if (readModel.SendAs != null)
                    {
                        fromId = readModel.SendAs.ToPeer();
                    }

                    m.FromId = fromId;
                    m.Out = ComputeChannelMessageOut(selfUserId, readModel.ToPeerType, readModel.SenderPeerId, readModel.SavedPeerId, readModel.SendAs);

                    if (readModel.MentionedUserIds?.Contains(selfUserId) ?? false)
                    {
                        m.Mentioned = true;
                        m.MediaUnread = IsMentionUnread(mentionReadStates, readModel);
                    }

                    return m;
                }

            default:
                {
                    var m = messageLayeredService.GetConverter(Layers.LayerLatest).ToMessage(readModel);
                    var media = readModel.Media2 ?? readModel.Media.ToTObject<IMessageMedia>();

                    // Fix null Stickerset in already deserialized documents
                    if (media is TMessageMediaDocument { Document: TDocument doc })
                    {
                        // Ensure Attributes is not null
                        if (doc.Attributes == null)
                        {
                            doc.Attributes = new TVector<IDocumentAttribute>();
                        }

                        foreach (var attr in doc.Attributes)
                        {
                            if (attr is TDocumentAttributeSticker sticker && sticker.Stickerset == null)
                            {
                                sticker.Stickerset = new TInputStickerSetEmpty();
                            }
                            else if (attr is TDocumentAttributeCustomEmoji emoji && emoji.Stickerset == null)
                            {
                                emoji.Stickerset = new TInputStickerSetEmpty();
                            }
                        }
                    }

                    // Enrich documents in media with Attributes2 from database
                    media = EnrichMediaDocuments(media);
                    media = RevealPaidMediaIfPurchased(media, selfUserId, readModel, paidMediaDocs, adminChannelIds);
                    media = AdjustStoryMediaForViewer(media, selfUserId);

                    m.Media = messageMediaResponseService.ToLayeredData(media, Layers.LayerLatest);
                    m.Out = ComputeChannelMessageOut(selfUserId, readModel.ToPeerType, readModel.SenderPeerId, readModel.SavedPeerId, readModel.SendAs);
                    m.FromId = fromId;
                    if (readModel.FwdHeader != null)
                    {
                        m.FwdFrom = messageFwdHeaderLayeredService
                            .GetConverter(Layers.LayerLatest)
                            .ToMessageFwdHeader(readModel.FwdHeader);
                    }

                    if (readModel.ToPeerType == PeerType.Channel)
                    {
                        m.Replies = ToMessageReplies(readModel.Post, readModel.Reply,
                            GetThreadReadMaxId(threadReadMaxIds, readModel));
                        if (m.Replies != null && readModel.FwdHeader != null) // forward from linked channel
                        {
                            m.FromId = readModel.FwdHeader.FromId.ToPeer();
                            m.Out = false;
                        }

                        if (readModel.Post)
                        {
                            m.FromId = null;
                        }

                        if (readModel.SendAs != null)
                        {
                            m.FromId = readModel.SendAs.ToPeer();
                        }
                    }

                    if (m.QuickReplyShortcutId.HasValue)
                    {
                        // tdlib rejects a quick reply message that carries from_id.
                        m.Date = 0;
                        m.FromId = null;
                    }

                    if (m is TMessage tMsg && (tMsg.FromId == null || tMsg.FromId is TPeerChannel))
                    {
                        tMsg.FromBoostsApplied = null;
                    }

                    if (m.Out)
                    {
                        m.FromScheduled = readModel.FromScheduled;
                    }

                    if (pollMedia != null)
                    {
                        m.Media = pollMedia;
                    }

                    if (readModel.MentionedUserIds?.Contains(selfUserId) ?? false)
                    {
                        m.Mentioned = true;
                        m.MediaUnread = IsMentionUnread(mentionReadStates, readModel);
                    }

                    if (readModel.EncryptedData?.Length > 0)
                    {
                        m.Message = DecryptMessage(readModel.OwnerPeerId, readModel.MessageId, readModel.EncryptedData);
                    }

                    if (string.IsNullOrEmpty(m.Message))
                    {
                        m.Message = string.Empty;
                    }

                    if (m is TMessage message)
                    {
                        ApplyAiFields(message, readModel.RichMessage);
                        ApplyFactCheck(message, factChecks, readModel);
                    }

                    ApplyFromRank(m, fromRanks, readModel.ToPeerType, readModel.ToPeerId, readModel.Post);

                    // Set ChosenOrder for current user's reactions
                    if (m.Reactions is TMessageReactions mr && mr.Results?.Count > 0 && readModel.RecentReactions2 != null)
                    {
                        var myReactionIds = readModel.RecentReactions2
                            .Where(r => r.SenderUserId == selfUserId && r.Reaction is not TReactionPaid)
                            .Select((r, i) => (Id: r.Reaction.GetReactionKey(), Order: i))
                            .GroupBy(x => x.Id)
                            .ToDictionary(g => g.Key, g => g.First().Order);
                        foreach (var rc in mr.Results.OfType<TReactionCount>())
                        {
                            if (myReactionIds.TryGetValue(rc.Reaction.GetReactionKey(), out var order))
                                rc.ChosenOrder = order;
                        }
                        // Mark my reactions in recent_reactions
                        if (mr.RecentReactions != null)
                        {
                            // The public peer may be a channel. Match the same non-paid rows as MessageMapper.
                            var visible = readModel.RecentReactions2.Where(r => r.Reaction is not TReactionPaid);
                            reactionReadDates ??= LoadReactionReadDates(selfUserId, [readModel]);
                            var readDate = reactionReadDates.GetDate(readModel);
                            foreach (var (rr, row) in mr.RecentReactions.OfType<TMessagePeerReaction>().Zip(visible))
                            {
                                rr.My = row.SenderUserId == selfUserId;
                                rr.Unread = readModel.SenderUserId == selfUserId &&
                                    ReactionReadState.IsUnread(row, selfUserId, readDate);
                            }
                        }

                        // Mark my entry in the paid reaction leaderboard. Anonymous entries carry no
                        // peer in the response, so match them by the server-side sender id.
                        if (mr.TopReactors != null && readModel.TopReactors != null)
                        {
                            var myIndexes = readModel.TopReactors
                                .Select((r, i) => (r, i))
                                .Where(x => x.r.SenderUserId == selfUserId)
                                .Select(x => x.i)
                                .ToHashSet();

                            var index = 0;
                            foreach (var reactor in mr.TopReactors.OfType<TMessageReactor>())
                            {
                                if (myIndexes.Contains(index))
                                {
                                    reactor.My = true;
                                }

                                index++;
                            }
                        }
                    }

                    if (m is TMessage guest && readModel.GuestInlineId.HasValue && readModel.ViaBotId is long guestBot)
                        SetGuest(guest, guestBot, readModel.SenderUserId);
                    return m;
                }
        }
    }

    private HashSet<(long Peer, int Message)> LoadUnreadPolls(long userId, IEnumerable<IMessageReadModel> messages)
    {
        var dialogs = messages.Select(m => DialogId.Create(userId, m.ToPeerType, m.ToPeerId).Value).Distinct().ToList();
        if (dialogs.Count == 0) return [];
        var rows = mongoDatabase.GetCollection<DialogReadModel>("eventflow-dialogreadmodel")
            .Find(Builders<DialogReadModel>.Filter.In(d => d.Id, dialogs))
            .Project(d => new { d.ToPeerId, d.UnreadPolls }).ToList();
        return rows.SelectMany(d => (d.UnreadPolls ?? []).Select(p => (d.ToPeerId, p.MessageId))).ToHashSet();
    }

    private ReactionReadDates LoadReactionReadDates(long userId, IReadOnlyCollection<IMessageReadModel> messages)
    {
        if (userId <= 0)
        {
            return ReactionReadDates.Empty;
        }

        var query = GetReactionReadDatesQuery.ForMessages(userId, messages);
        if (query.Keys.Count == 0)
        {
            return ReactionReadDates.Empty;
        }

        var rows = mongoDatabase.GetCollection<UserConfigReadModel>("eventflow-userconfigreadmodel")
            .Find(row => row.UserId == userId && query.Keys.Contains(row.Key))
            .Project(row => new { row.Key, row.Value }).ToList();
        return new ReactionReadDates(rows.ToDictionary(row => row.Key, row => ReactionReadState.ParseReadDate(row.Value)));
    }

    public List<IMessage> ToMessageList(
        long selfUserId,
        IReadOnlyCollection<IMessageReadModel> messageReadModels,
        IReadOnlyCollection<IPollReadModel>? pollReadModels,
        IReadOnlyCollection<IPollAnswerVoterReadModel>? pollAnswerVoterReadModels,
        IReadOnlyCollection<IUserReactionReadModel>? userReactionReadModels
    )
    {
        var messages = new List<IMessage>();
        var pollReadModelsDict = pollReadModels?.ToDictionary(p => p.PollId) ?? [];
        var unreadPolls = LoadUnreadPolls(selfUserId, messageReadModels.Where(m => m.PollId.HasValue &&
            pollReadModelsDict.TryGetValue(m.PollId.Value, out var p) && p.PublicVoters && p.CreatorUserId == selfUserId));
        var pollAnswerVoterReadModelsDict =
            pollAnswerVoterReadModels
                ?.GroupBy(p => p.PollId)
                .ToDictionary(k => k.Key, v => v.Select(x => x.Option).ToList()) ?? [];

        var pollConverter = pollLayeredService.GetConverter(Layers.LayerLatest);
        var factChecks = LoadFactChecks(selfUserId, messageReadModels);
        var threadReadMaxIds = LoadThreadReadMaxIds(selfUserId, messageReadModels);
        var fromRanks = LoadFromRanks(ToFromRankKeys(messageReadModels));
        var mentionReadStates = LoadMentionReadStates(selfUserId, messageReadModels);
        var reactionReadDates = LoadReactionReadDates(selfUserId, messageReadModels);
        var paidMediaDocs = LoadPaidMediaBatch(messageReadModels);
        var adminChannelIds = LoadPaidMediaAdminChannels(selfUserId, paidMediaDocs.Values);

        foreach (var readModel in messageReadModels)
        {
            IMessageMedia? media = null;
            if (readModel.PollId.HasValue)
            {
                pollReadModelsDict.TryGetValue(readModel.PollId.Value, out var poll);
                pollAnswerVoterReadModelsDict.TryGetValue(
                    readModel.PollId.Value,
                    out var chosenOptions
                );

                if (poll != null)
                {
                    var results = pollConverter.ToPollResults(poll, chosenOptions, selfUserId: selfUserId);
                    if (results is TPollResults personal)
                        personal.HasUnreadVotes = unreadPolls.Contains((readModel.ToPeerId, readModel.MessageId));
                    media = new TMessageMediaPoll
                    {
                        AttachedMedia = poll.AttachedMedia.ToTObject<IMessageMedia>(),
                        Poll = pollConverter.ToPoll(poll, selfUserId),
                        Results = results,
                    };
                }
            }

            messages.Add(ToMessage(selfUserId, readModel, media, null, factChecks, threadReadMaxIds,
                fromRanks, mentionReadStates, paidMediaDocs, adminChannelIds, reactionReadDates));
        }

        GiftMessageCraftAvailability.ApplyAsync(mongoDatabase, messages).GetAwaiter().GetResult();
        return messages;
    }

    /// <summary>
    /// Computes <c>message.out</c>, accounting for monoforum admin messages sent on behalf of the
    /// broadcast channel (<c>SendAs</c> is a channel peer and <c>SavedPeerId</c> is the topic owner):
    /// any channel admin viewing that topic sees channel-authored messages as outgoing (<c>out = true</c>),
    /// whereas the topic owner sees them as incoming (<c>out = false</c>).
    /// </summary>
    private static bool ComputeChannelMessageOut(
        long selfUserId,
        PeerType toPeerType,
        long senderPeerId,
        Peer? savedPeerId,
        Peer? sendAs)
    {
        if (toPeerType == PeerType.Channel &&
            savedPeerId is { PeerType: PeerType.User } &&
            sendAs is { PeerType: PeerType.Channel })
        {
            return selfUserId > 0 && selfUserId != savedPeerId.PeerId;
        }

        return senderPeerId == selfUserId;
    }

    public IMessage ToMessage(
        long selfUserId,
        MessageItem item,
        List<long>? userReactionIds = null,
        bool mentioned = false
    )
    {
        var isOut = item.IsOut;
        var fromId = item.SenderPeer.ToPeer();

        if (item.ToPeer.PeerType == PeerType.Channel /*&& selfUserId != 0*/)
        {
            isOut = ComputeChannelMessageOut(selfUserId, item.ToPeer.PeerType, item.SenderPeer.PeerId, item.SavedPeerId, item.SendAs);
        }

        switch (item.SendMessageType)
        {
            case SendMessageType.MessageService:
                {
                    if (item.ToPeer.PeerType == PeerType.Channel)
                    {
                        if (
                            (item.Post && item.MessageAction is not TMessageActionBoostApply)
                            || item.MessageSubType == MessageSubType.CreateChannel
                            || item.MessageSubType == MessageSubType.SetHistoryTtl
                        )
                        {
                            fromId = null;
                        }
                    }

                    var m = messageServiceLayeredService.GetConverter(Layers.LayerLatest).ToMessage(item);

                    m.Out = isOut;
                    m.Mentioned = mentioned;
                    m.MediaUnread = mentioned;
                    m.FromId = fromId;
                    if (item.SendAs != null)
                    {
                        m.FromId = item.SendAs.ToPeer();
                    }

                    return m;
                }

            default:
                {
                    // Enrich documents in media with Attributes2 from database
                    var enrichedMedia = EnrichMediaDocuments(item.Media);
                    enrichedMedia = RevealPaidMediaForItem(enrichedMedia, selfUserId, item);
                    var media = messageMediaResponseService.ToLayeredData(enrichedMedia, Layers.LayerLatest);
                    var m = messageLayeredService.GetConverter(Layers.LayerLatest).ToMessage(item);

                    m.Media = media;
                    m.Out = isOut;
                    m.Mentioned = mentioned;
                    m.MediaUnread = mentioned;
                    m.FromId = fromId;

                    if (item.FwdHeader != null)
                    {
                        m.FwdFrom = messageFwdHeaderLayeredService
                            .GetConverter(Layers.LayerLatest)
                            .ToMessageFwdHeader(item.FwdHeader);
                    }

                    if (item.Post)
                    {
                        m.FromId = null;
                    }

                    if (item.ToPeer.PeerType == PeerType.Channel)
                    {
                        m.Replies = ToMessageReplies(item.Post, item.Reply);
                        if (m.Replies != null && item.FwdHeader?.SavedFromPeer != null) // forward from linked channel
                        {
                            //m.FromId = _peerHelper.ToPeer(PeerType.Channel, item.FwdHeader.SavedFromPeer.PeerId);
                            m.FromId = item.FwdHeader.SavedFromPeer.ToPeer();
                            m.Out = false;
                        }

                        if (item.Post)
                        {
                            m.FromId = null;
                        }

                        if (item.SendAs != null)
                        {
                            m.FromId = item.SendAs.ToPeer();
                        }
                    }


                    if (m.QuickReplyShortcutId.HasValue)
                    {
                        // tdlib rejects a quick reply message that carries from_id.
                        m.Date = 0;
                        m.FromId = null;
                    }

                    if (m is TMessage tMsg && (tMsg.FromId == null || tMsg.FromId is TPeerChannel))
                    {
                        tMsg.FromBoostsApplied = null;
                    }

                    if (m.Out)
                    {
                        m.FromScheduled = item.ScheduleDate.HasValue || item.FromScheduled;
                    }

                    if (item.EncryptedData?.Length > 0)
                    {
                        m.Message = DecryptMessage(item.OwnerPeer.PeerId, item.MessageId, item.EncryptedData);
                    }

                    if (m is TMessage rich) ApplyAiFields(rich, item.RichMessage);

                    if (item.ToPeer.PeerType == PeerType.Channel && !item.Post)
                    {
                        ApplyFromRank(m, LoadFromRanks([(item.ToPeer.PeerId, item.SenderUserId)]),
                            item.ToPeer.PeerType, item.ToPeer.PeerId, item.Post);
                    }

                    if (m is TMessage itemMessage && !IsBotUserId(selfUserId))
                    {
                        var factCheck = LoadFactCheckForItem(item);
                        if (factCheck != null)
                        {
                            itemMessage.Factcheck = factCheck;
                        }
                    }

                    if (m is TMessage guest && item.GuestInlineId.HasValue && item.ViaBotId is long guestBot)
                        SetGuest(guest, guestBot, item.SenderUserId);
                    return m;
                }
        }
    }

    private static void SetGuest(TMessage message, long bot, long invoker)
    {
        message.FromId = new TPeerUser { UserId = bot };
        message.GuestchatViaFrom = new TPeerUser { UserId = invoker };
        message.ViaBotId = null;
        message.Out = false;
    }

    private void ApplyAiFields(TMessage message, StoredRichMessage? stored)
    {
        if (appConfigHelper?.GetBoolValue("summarize_enabled", false) == true)
            message.SummaryFromLanguage = Services.Ai.SummaryLanguage.Hint(message.Message);
        if (stored == null) return;
        var data = stored.Data;
        if (stored.EncryptionOwnerId is { } owner)
        {
            if (!TryDecryptMessage(owner, message.Id, data, out var encoded))
                Services.Ai.AiTextService.AiRequestFailedError.ThrowRpcError();
            data = Convert.FromBase64String(encoded);
        }
        message.RichMessage = data.ToTObject<IRichMessage>();
    }

    private static bool IsBotUserId(long userId) =>
        userId is >= MyTelegramConsts.BotUserInitId and <= MyTelegramConsts.ChatIdInitId;

    private IReadOnlyDictionary<string, IFactCheck> LoadFactChecks(
        long selfUserId,
        IReadOnlyCollection<IMessageReadModel> messageReadModels)
    {
        if (IsBotUserId(selfUserId) || messageReadModels.Count == 0)
        {
            return new Dictionary<string, IFactCheck>(StringComparer.Ordinal);
        }

        try
        {
            var keys = new HashSet<(long OwnerPeerId, int MessageId)>();
            foreach (var readModel in messageReadModels)
            {
                if (!FactCheckHelper.CanMessageHaveFactCheck(readModel))
                {
                    continue;
                }

                keys.Add((readModel.OwnerPeerId, readModel.MessageId));
                if (FactCheckHelper.TryGetForwardedChannelPostKey(readModel.FwdHeader, out var forwardedKey))
                {
                    keys.Add(forwardedKey);
                }
            }

            if (keys.Count == 0)
            {
                return new Dictionary<string, IFactCheck>(StringComparer.Ordinal);
            }

            var docs = FactCheckHelper.FindMany(mongoDatabase, keys);
            var map = new Dictionary<string, IFactCheck>(docs.Count, StringComparer.Ordinal);
            foreach (var doc in docs)
            {
                var key = FactCheckHelper.Key(
                    FactCheckHelper.GetInt64(doc, "OwnerPeerId"),
                    FactCheckHelper.GetInt32(doc, "MessageId"));
                map[key] = FactCheckHelper.ToFactCheck(doc, needCheck: true);
            }

            return map;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load factcheck batch");
            return new Dictionary<string, IFactCheck>(StringComparer.Ordinal);
        }
    }

    private IFactCheck? LoadFactCheckForItem(MessageItem item)
    {
        if (!FactCheckHelper.CanMessageHaveFactCheck(item))
        {
            return null;
        }

        try
        {
            var directKey = (item.OwnerPeer.PeerId, item.MessageId);
            var keys = new List<(long OwnerPeerId, int MessageId)>(2) { directKey };
            var hasForwarded = FactCheckHelper.TryGetForwardedChannelPostKey(item.FwdHeader, out var forwardedKey);
            if (hasForwarded && forwardedKey != directKey)
            {
                keys.Add(forwardedKey);
            }

            var docs = FactCheckHelper.FindMany(mongoDatabase, keys);
            if (docs.Count == 0)
            {
                return null;
            }

            BsonDocument? forwardedDoc = null;
            foreach (var doc in docs)
            {
                var ownerId = FactCheckHelper.GetInt64(doc, "OwnerPeerId");
                var msgId = FactCheckHelper.GetInt32(doc, "MessageId");
                if (ownerId == directKey.PeerId && msgId == directKey.MessageId)
                {
                    return FactCheckHelper.ToFactCheck(doc, needCheck: true);
                }

                if (hasForwarded && ownerId == forwardedKey.OwnerPeerId && msgId == forwardedKey.MessageId)
                {
                    forwardedDoc = doc;
                }
            }

            return forwardedDoc != null ? FactCheckHelper.ToFactCheck(forwardedDoc, needCheck: true) : null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load factcheck for item: ownerPeerId={OwnerPeerId}, msgId={MsgId}",
                item.OwnerPeer.PeerId, item.MessageId);
            return null;
        }
    }

    private static void ApplyFactCheck(
        TMessage message,
        IReadOnlyDictionary<string, IFactCheck>? factChecks,
        IMessageReadModel readModel)
    {
        if (factChecks == null || factChecks.Count == 0 || !FactCheckHelper.CanMessageHaveFactCheck(readModel))
        {
            return;
        }

        if (factChecks.TryGetValue(FactCheckHelper.Key(readModel.OwnerPeerId, readModel.MessageId), out var direct))
        {
            message.Factcheck = direct;
            return;
        }

        if (FactCheckHelper.TryGetForwardedChannelPostKey(readModel.FwdHeader, out var forwardedKey) &&
            factChecks.TryGetValue(FactCheckHelper.Key(forwardedKey.OwnerPeerId, forwardedKey.MessageId), out var forwarded))
        {
            message.Factcheck = forwarded;
        }
    }

    /// <summary>
    /// How far the user has read each thread whose root is in <paramref name="messageReadModels"/>,
    /// keyed by <c>{channelId}-{rootMessageId}</c>. Only threads living in the chat itself are looked
    /// up: the comment count shown on a channel post belongs to a thread in the linked discussion
    /// group, whose read state the client obtains from messages.getDiscussionMessage instead.
    /// See https://corefork.telegram.org/api/threads
    /// </summary>
    private IReadOnlyDictionary<string, int> LoadThreadReadMaxIds(long selfUserId,
        IReadOnlyCollection<IMessageReadModel> messageReadModels)
    {
        var empty = new Dictionary<string, int>(StringComparer.Ordinal);
        if (selfUserId <= 0)
        {
            return empty;
        }

        var ids = messageReadModels
            .Where(p => p is { Post: false, Reply: not null, ToPeerType: PeerType.Channel })
            .Select(p => $"{selfUserId}-{p.OwnerPeerId}-{p.MessageId}")
            .Distinct()
            .ToList();

        if (ids.Count == 0)
        {
            return empty;
        }

        try
        {
            var documents = mongoDatabase.GetCollection<BsonDocument>("thread_read_state")
                .Find(Builders<BsonDocument>.Filter.In("_id", ids))
                .ToList();

            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var document in documents)
            {
                var key = $"{document.GetValue("ChannelId", 0L).ToInt64()}-{document.GetValue("TopMsgId", 0).ToInt32()}";
                result[key] = document.GetValue("ReadInboxMaxId", 0).ToInt32();
            }

            return result;
        }
        catch (MongoException ex)
        {
            logger.LogWarning(ex, "Failed to load thread read state batch");
            return empty;
        }
    }

    /// <summary>
    /// Which mentions in <paramref name="messageReadModels"/> the user has already read, keyed by
    /// <c>{peerType}-{peerId}</c>. Without it every mention would keep <c>media_unread</c> set and the
    /// @ badge would come back on the next sync. See https://corefork.telegram.org/api/mentions
    /// </summary>
    private IReadOnlyDictionary<string, MentionReadStateDocument> LoadMentionReadStates(long selfUserId,
        IReadOnlyCollection<IMessageReadModel> messageReadModels)
    {
        var empty = new Dictionary<string, MentionReadStateDocument>(StringComparer.Ordinal);
        if (selfUserId <= 0)
        {
            return empty;
        }

        var peers = messageReadModels
            .Where(p => p.MentionedUserIds?.Contains(selfUserId) ?? false)
            .Select(p => new Peer(p.ToPeerType, p.ToPeerId))
            .Distinct()
            .ToList();

        if (peers.Count == 0)
        {
            return empty;
        }

        try
        {
            var ids = peers.Select(p => $"{selfUserId}-{(int)p.PeerType}-{p.PeerId}").ToList();
            var documents = mongoDatabase.GetCollection<MentionReadStateDocument>("mention_read_state")
                .Find(Builders<MentionReadStateDocument>.Filter.In(p => p.Id, ids))
                .ToList();

            return documents.ToDictionary(
                p => IMentionReadStateService.Key(new Peer((PeerType)p.PeerType, p.PeerId)),
                p => p,
                StringComparer.Ordinal);
        }
        catch (MongoException ex)
        {
            logger.LogWarning(ex, "Failed to load mention read state batch");
            return empty;
        }
    }

    private static bool IsMentionUnread(IReadOnlyDictionary<string, MentionReadStateDocument>? mentionReadStates,
        IMessageReadModel readModel)
    {
        if (mentionReadStates == null)
        {
            return true;
        }

        mentionReadStates.TryGetValue(IMentionReadStateService.Key(new Peer(readModel.ToPeerType, readModel.ToPeerId)),
            out var state);

        return IMentionReadStateService.IsUnread(state, readModel.MessageId);
    }

    /// <summary>
    /// The tag of every message sender listed in <paramref name="senders"/>, keyed by
    /// <c>{channelId}-{userId}</c>. message.from_rank always has to carry the <i>current</i> tag, so
    /// it is resolved when the message is read instead of being frozen into it when it was sent.
    /// See https://corefork.telegram.org/api/rank
    /// </summary>
    private IReadOnlyDictionary<string, string> LoadFromRanks(
        IReadOnlyCollection<(long ChannelId, long UserId)> senders)
    {
        var empty = new Dictionary<string, string>(StringComparer.Ordinal);
        var pairs = senders.Where(p => p is { ChannelId: > 0, UserId: > 0 }).Distinct().ToList();
        if (pairs.Count == 0)
        {
            return empty;
        }

        try
        {
            var ids = pairs.Select(p => ChannelMemberId.Create(p.ChannelId, p.UserId).Value).ToList();
            var documents = mongoDatabase.GetCollection<BsonDocument>("eventflow-channelmemberreadmodel")
                .Find(Builders<BsonDocument>.Filter.In("_id", ids))
                .Project(Builders<BsonDocument>.Projection
                    .Include("ChannelId")
                    .Include("UserId")
                    .Include("Rank"))
                .ToList();

            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var document in documents)
            {
                var rank = document.GetValue("Rank", BsonNull.Value);
                if (rank.BsonType != BsonType.String || rank.AsString.Length == 0)
                {
                    continue;
                }

                var key = FromRankKey(document.GetValue("ChannelId", 0L).ToInt64(),
                    document.GetValue("UserId", 0L).ToInt64());
                result[key] = rank.AsString;
            }

            return result;
        }
        catch (MongoException ex)
        {
            logger.LogWarning(ex, "Failed to load from_rank batch");
            return empty;
        }
    }

    private static string FromRankKey(long channelId, long userId)
    {
        return $"{channelId}-{userId}";
    }

    /// <summary>
    /// The (supergroup, sender) pairs whose tag has to be resolved. Channel posts carry no sender and
    /// therefore no tag.
    /// </summary>
    private static List<(long ChannelId, long UserId)> ToFromRankKeys(
        IReadOnlyCollection<IMessageReadModel> messageReadModels)
    {
        return messageReadModels
            .Where(p => p is { ToPeerType: PeerType.Channel, Post: false, SendMessageType: not SendMessageType.MessageService })
            .Select(p => (p.ToPeerId, p.SenderPeerId))
            .Distinct()
            .ToList();
    }

    /// <summary>
    /// Sets message.from_rank for a message sent by a member of a supergroup. Channel posts and
    /// messages sent on behalf of a peer other than a user carry no tag.
    /// </summary>
    private static void ApplyFromRank(IMessage message,
        IReadOnlyDictionary<string, string>? fromRanks,
        PeerType toPeerType,
        long toPeerId,
        bool post)
    {
        if (fromRanks == null || fromRanks.Count == 0 || post || toPeerType != PeerType.Channel)
        {
            return;
        }

        if (message is not TMessage tMessage || tMessage.FromId is not TPeerUser fromUser)
        {
            return;
        }

        if (fromRanks.TryGetValue(FromRankKey(toPeerId, fromUser.UserId), out var rank))
        {
            tMessage.FromRank = rank;
        }
    }

    private static int? GetThreadReadMaxId(IReadOnlyDictionary<string, int>? threadReadMaxIds,
        IMessageReadModel readModel)
    {
        if (threadReadMaxIds == null)
        {
            return null;
        }

        return threadReadMaxIds.TryGetValue($"{readModel.OwnerPeerId}-{readModel.MessageId}", out var readMaxId)
            ? readMaxId
            : null;
    }

    protected IMessageReplies? ToMessageReplies(bool post, MessageReply? reply, int? readMaxId = null)
    {
        if (reply == null)
        {
            return null;
        }

        if (post)
        {
            if (reply.ChannelId == null)
            {
                return null;
            }
        }

        var messageReplies = new TMessageReplies
        {
            Comments = post,
            MaxId = reply.MaxId,
            Replies = reply.Replies,
            RepliesPts = reply.RepliesPts,
            ReadMaxId = readMaxId
        };

        if (post)
        {
            messageReplies.ChannelId = reply.ChannelId;
            messageReplies.RecentRepliers = [];
            if (reply.RecentRepliers?.Count > 0)
            {
                messageReplies.RecentRepliers = [.. reply.RecentRepliers.Select(p => p.ToPeer())];
            }
        }

        return messageReplies;
    }

    public string DecryptMessage(long ownerPeerId, int messageId, ReadOnlyMemory<byte>? encryptedData)
    {
        TryDecryptMessage(ownerPeerId, messageId, encryptedData, out var text);
        return text;
    }

    public bool TryDecryptMessage(long ownerPeerId, int messageId, ReadOnlyMemory<byte>? encryptedData, out string text)
    {
        text = string.Empty;
        // Minimum layout: 4-byte keyId + 12-byte nonce + 16-byte tag = 32 bytes.
        if (encryptedData == null || encryptedData.Value.Length < 32)
        {
            return false;
        }

        var encryptedSpan = encryptedData.Value.Span;
        var keyId = BinaryPrimitives.ReadInt32LittleEndian(encryptedSpan);

        var key = options.CurrentValue.EncryptionConfig?.MessageKeys?.FirstOrDefault(k => k.Id == keyId);
        if (key == null)
        {
            return false;
        }

        var tempBytes = ArrayPool<byte>.Shared.Rent(encryptedSpan.Length);
        try
        {
            var span = tempBytes.AsSpan(0, encryptedSpan.Length);
            var count = dataEncryptionHelper.Decrypt(Encoding.UTF8.GetBytes(key.Key), ownerPeerId, encryptedSpan.Slice(4), span);
            text = Encoding.UTF8.GetString(span.Slice(0, count));
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to decrypt message: ownerPeerId={OwnerPeerId}, messageId={MessageId}", ownerPeerId, messageId);
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tempBytes, clearArray: true);
        }
    }

    private IReadOnlyDictionary<string, PaidMediaDocument> LoadPaidMediaBatch(
        IReadOnlyCollection<IMessageReadModel> messageReadModels)
    {
        try
        {
            return PaidMediaHelper.ResolveBatchForReadModels(mongoDatabase, messageReadModels);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to batch-load paid media documents");
            return new Dictionary<string, PaidMediaDocument>(StringComparer.Ordinal);
        }
    }

    private IReadOnlySet<long> LoadPaidMediaAdminChannels(
        long selfUserId,
        IEnumerable<PaidMediaDocument> paidMediaDocs)
    {
        if (selfUserId <= 0)
        {
            return new HashSet<long>();
        }

        var channelIds = paidMediaDocs
            .Where(d => d.IsChannelPost && d.ChannelId > 0 && !PaidMediaHelper.IsPurchasedBy(d, selfUserId))
            .Select(d => d.ChannelId)
            .Distinct()
            .ToList();

        return channelIds.Count == 0
            ? new HashSet<long>()
            : PaidMediaHelper.LoadAdminChannelIds(mongoDatabase, selfUserId, channelIds);
    }

    private IMessageMedia? RevealPaidMediaIfPurchased(
        IMessageMedia? media,
        long selfUserId,
        IMessageReadModel readModel,
        IReadOnlyDictionary<string, PaidMediaDocument>? paidMediaDocs = null,
        IReadOnlySet<long>? adminChannelIds = null)
    {
        if (media is not TMessageMediaPaidMedia paidMedia || selfUserId <= 0)
            return media;

        try
        {
            PaidMediaDocument? doc = null;
            if (paidMediaDocs != null)
            {
                paidMediaDocs.TryGetValue(PaidMediaHelper.MakeId(readModel.OwnerPeerId, readModel.MessageId), out doc);
            }
            else
            {
                var batch = PaidMediaHelper.ResolveBatchForReadModels(mongoDatabase, [readModel]);
                batch.TryGetValue(PaidMediaHelper.MakeId(readModel.OwnerPeerId, readModel.MessageId), out doc);
            }

            if (doc == null)
                return media;

            var canView = PaidMediaHelper.IsPurchasedBy(doc, selfUserId);
            if (!canView && doc.IsChannelPost && doc.ChannelId > 0)
            {
                canView = adminChannelIds != null
                    ? adminChannelIds.Contains(doc.ChannelId)
                    : PaidMediaHelper.LoadAdminChannelIds(mongoDatabase, selfUserId, [doc.ChannelId]).Contains(doc.ChannelId);
            }

            if (!canView)
                return media;

            // Never mutate paidMedia in-place: read-model media instances can be shared across calls.
            return new TMessageMediaPaidMedia
            {
                StarsAmount = paidMedia.StarsAmount,
                ExtendedMedia = PaidMediaHelper.ToRevealedExtendedMedia(doc.ExtendedMedia)
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to reveal paid media: ownerPeerId={OwnerPeerId}, msgId={MsgId}", readModel.OwnerPeerId, readModel.MessageId);
            return media;
        }
    }

    private IMessageMedia? RevealPaidMediaForItem(IMessageMedia? media, long selfUserId, MessageItem item)
    {
        if (media is not TMessageMediaPaidMedia paidMedia || selfUserId <= 0)
            return media;

        try
        {
            var doc = PaidMediaHelper.ResolveForMessageItem(mongoDatabase, item);
            if (doc == null)
                return media;

            var canView = PaidMediaHelper.IsPurchasedBy(doc, selfUserId)
                          || (doc.IsChannelPost && doc.ChannelId > 0 &&
                              PaidMediaHelper.LoadAdminChannelIds(mongoDatabase, selfUserId, [doc.ChannelId])
                                  .Contains(doc.ChannelId));
            if (!canView)
                return media;

            return new TMessageMediaPaidMedia
            {
                StarsAmount = paidMedia.StarsAmount,
                ExtendedMedia = PaidMediaHelper.ToRevealedExtendedMedia(doc.ExtendedMedia)
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to reveal paid media for item: ownerPeerId={OwnerPeerId}, msgId={MsgId}", item.OwnerPeer.PeerId, item.MessageId);
            return media;
        }
    }

    internal static void ApplyStickerAttributes(TDocument document, BsonDocument row)
    {
        var attributes = StickerAttributeSerializer.Read(row);
        if (!attributes.Any(attribute => attribute is TDocumentAttributeSticker))
        {
            return;
        }

        foreach (var sticker in attributes.OfType<TDocumentAttributeSticker>())
        {
            sticker.Stickerset ??= new TInputStickerSetEmpty();
        }

        document.Attributes = new TVector<IDocumentAttribute>(attributes);
    }

    private IMessageMedia? EnrichMediaDocuments(IMessageMedia? media)
    {
        if (media is not TMessageMediaDocument mediaDoc || mediaDoc.Document is not TDocument doc)
        {
            return media;
        }

        try
        {
            // Load document from MongoDB to get Attributes2 with stickerset info
            var docCol = mongoDatabase.GetCollection<BsonDocument>("eventflow-documentreadmodel");
            var filter = Builders<BsonDocument>.Filter.Eq("DocumentId", doc.Id);
            var docBson = docCol.Find(filter).FirstOrDefault();

            if (docBson != null)
            {
                ApplyStickerAttributes(doc, docBson);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "EnrichMediaDocuments failed for doc {DocumentId}", doc.Id);
        }

        return media;
    }

    private static IMessageMedia? AdjustStoryMediaForViewer(IMessageMedia? media, long selfUserId)
    {
        if (media is not TMessageMediaStory { Story: TStoryItem storyItem } storyMedia)
        {
            return media;
        }

        var isOwner = storyMedia.Peer is TPeerUser peerUser && peerUser.UserId == selfUserId;
        var expectedOut = isOwner;
        var expectedMin = !isOwner;
        if (storyItem.Out == expectedOut && storyItem.Min == expectedMin)
        {
            return media;
        }

        return new TMessageMediaStory
        {
            ViaMention = storyMedia.ViaMention,
            Peer = storyMedia.Peer,
            Id = storyMedia.Id,
            Story = new TStoryItem
            {
                Pinned = storyItem.Pinned,
                Public = storyItem.Public,
                CloseFriends = storyItem.CloseFriends,
                Min = expectedMin,
                Noforwards = storyItem.Noforwards,
                Edited = storyItem.Edited,
                Contacts = storyItem.Contacts,
                SelectedContacts = storyItem.SelectedContacts,
                Out = expectedOut,
                Id = storyItem.Id,
                Date = storyItem.Date,
                FromId = storyItem.FromId,
                FwdFrom = storyItem.FwdFrom,
                ExpireDate = storyItem.ExpireDate,
                Caption = storyItem.Caption,
                Entities = storyItem.Entities,
                Media = storyItem.Media,
                MediaAreas = storyItem.MediaAreas,
                Privacy = storyItem.Privacy,
                Views = storyItem.Views,
                SentReaction = storyItem.SentReaction,
                Albums = storyItem.Albums,
                Music = storyItem.Music
            }
        };
    }
}
