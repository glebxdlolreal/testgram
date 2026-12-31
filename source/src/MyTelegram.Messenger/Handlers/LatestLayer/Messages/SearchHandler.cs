using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Shared;
using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Takeout;
using MyTelegram.QueryHandlers.MongoDB.Messaging;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Search for messages.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 403 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 FROM_PEER_INVALID The specified from_id is invalid.
/// 400 INPUT_FILTER_INVALID The specified filter is invalid.
/// 400 INPUT_USER_DEACTIVATED The specified user was deleted.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 PEER_ID_NOT_SUPPORTED The provided peer ID is not supported.
/// 400 SEARCH_QUERY_EMPTY The search query is empty.
/// 400 TAKEOUT_INVALID The specified takeout ID is invalid.
/// 400 USER_ID_INVALID The provided user ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.search"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SearchHandler(
    IMessageAppService messageAppService,
    ITokenizer tokenizer,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IChannelAppService channelAppService,
    IGetHistoryConverterService getHistoryConverterService,
    IQueryProcessor queryProcessor,
    IMongoDatabase mongoDatabase,
    IMessageEncryptionHelper messageEncryptionHelper,
    ITakeoutSessionResolver? takeoutSessionResolver = null) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSearch, IMessages>
{
    private const int MinTextSearchLength = 2;
    private const int MaxSearchLimit = 100;

    protected override async Task<IMessages> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestSearch obj)
    {
        var userId = input.UserId;
        var peer = peerHelper.GetPeer(obj.Peer, userId);
        var fromPeer = obj.FromId == null ? null : peerHelper.GetPeer(obj.FromId, userId);

        Peer? savedPeer = null;
        if (obj.SavedPeerId != null && obj.SavedPeerId is not TInputPeerEmpty)
        {
            await accessHashHelper.CheckAccessHashAsync(input, obj.SavedPeerId);
            savedPeer = peerHelper.GetPeer(obj.SavedPeerId, userId);
        }

        var isSavedMessages = SavedMessagesHelper.IsSavedMessagesPeer(peer, userId);
        var hasSavedReaction = isSavedMessages && obj.SavedReaction is { Count: > 0 };
        var hasSavedPeer = isSavedMessages && savedPeer != null && savedPeer.PeerType != PeerType.Empty;

        var search = MessageSearch.Parse(obj.Q, hasChat: peer.PeerType != PeerType.Empty);
        var q = search.Text;
        var messageTypes = MessageFilterHelper.GetMessageTypes(obj.Filter);
        var isPinned = MessageFilterHelper.IsPinnedFilter(obj.Filter);
        var myMentionsOnly = MessageFilterHelper.IsMyMentionsFilter(obj.Filter);
        var messageActionType = MessageFilterHelper.GetMessageActionType(obj.Filter);
        var urlOnly = MessageFilterHelper.IsUrlFilter(obj.Filter);
        var roundVideoOnly = MessageFilterHelper.IsRoundVideoOnlyFilter(obj.Filter);
        var roundVoiceOnly = MessageFilterHelper.IsRoundVoiceFilter(obj.Filter);
        var phoneCallMissedOnly = MessageFilterHelper.IsPhoneCallMissedOnlyFilter(obj.Filter);
        var hasFilter = messageTypes.Count > 0 ||
                        isPinned ||
                        myMentionsOnly ||
                        messageActionType.HasValue ||
                        urlOnly ||
                        hasSavedReaction ||
                        hasSavedPeer ||
                        fromPeer != null ||
                        obj.TopMsgId is > 0 ||
                        obj.MinDate > 0 ||
                        obj.MaxDate > 0;

        if (search.Mode == MessageSearchMode.Text && q.Length == 0 && !hasFilter)
        {
            RpcErrors.RpcErrors400.SearchQueryEmpty.ThrowRpcError();
        }

        if (search.Mode == MessageSearchMode.Text && q.Length is > 0 and < MinTextSearchLength)
        {
            if (!hasFilter)
            {
                RpcErrors.RpcErrors400.QueryTooShort.ThrowRpcError();
            }

            q = string.Empty;
        }

        var limit = NormalizeLimit(obj.Limit);

        // Saved Messages search with saved_reaction and/or saved_peer_id: filter authoritatively
        // before Limit/OffsetId, supporting legacy SavedPeerId==null fallback, U+FE0F-normalized
        // tag matching, exact TMessagesSlice.Count, and unsigned VectorHashHelper.
        if (hasSavedReaction || hasSavedPeer)
        {
            return await SearchSavedMessagesAsync(
                input,
                obj,
                search with { Text = q },
                messageTypes,
                isPinned,
                savedPeer,
                hasSavedReaction ? obj.SavedReaction : null,
                limit);
        }

        var generalTopic = false;
        var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : userId;

        // Channel messages are stored with OwnerPeerId = channelId, and the search query filters on
        // that alone, so without a membership gate any user could read a private channel's history by
        // guessing its (sequential) id — the access hash on the input peer is not validated. This
        // mirrors the check messages.getHistory already performs.
        if (peer.PeerType == PeerType.Channel)
        {
            var channelReadModel = await channelAppService.GetAsync((long?)peer.PeerId);
            if (channelReadModel == null)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }

            generalTopic = channelReadModel!.Forum && obj.TopMsgId == 1;

            // Per https://corefork.telegram.org/api/takeout: when exporting a left private channel
            // or supergroup, getHistory returns CHANNEL_PRIVATE and clients fall back to
            // messages.search(peer, q="", from_id=inputPeerSelf) inside the takeout session to
            // export only the user's own messages.
            var takeoutSession = TakeoutContext.CurrentSession ??
                                 (takeoutSessionResolver != null ? await takeoutSessionResolver.ResolveAsync(input) : null);
            var allowTakeoutLeftSelfSearch =
                takeoutSession != null &&
                fromPeer is { PeerType: PeerType.Self or PeerType.User } &&
                fromPeer.PeerId == userId &&
                await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(peer.PeerId, userId)) is { Left: true };

            if (!allowTakeoutLeftSelfSearch &&
                await channelAppService.SendRpcErrorIfNotChannelMemberAsync(input, channelReadModel!))
            {
                return null!;
            }
        }

        var range = peer.PeerType != PeerType.Channel ? MessageRangeContext.CurrentRange : null;
        var tokens = search.Mode == MessageSearchMode.Text ? tokenizer.BuildSearchTokens(q) : null;
        var getMessageOutput = await messageAppService.SearchAsync(new SearchInput
        {
            OwnerPeerId = ownerPeerId,
            SelfUserId = userId,
            Limit = limit,
            SearchMode = search.Mode,
            Q = q,
            OffsetId = obj.OffsetId,
            AddOffset = obj.AddOffset,
            Peer = peer,
            MaxDate = obj.MaxDate,
            MaxId = obj.MaxId,
            MinDate = obj.MinDate,
            MinId = obj.MinId,
            RangeMinId = range is { IsFullRange: false } ? range.MinId : 0,
            RangeMaxId = range is { IsFullRange: false } ? range.MaxId : 0,
            MessageType = isPinned ? MessageType.Pinned : MessageType.Unknown,
            MessageTypes = urlOnly ? [] : messageTypes,
            MessageActionType = messageActionType,
            UrlOnly = urlOnly,
            RoundVideoOnly = roundVideoOnly,
            RoundVoiceOnly = roundVoiceOnly,
            PhoneCallMissedOnly = phoneCallMissedOnly,
            MyMentionsOnly = myMentionsOnly,
            Tokens = tokens,
            FilterSenderUserId = fromPeer?.PeerType is PeerType.User or PeerType.Self ? fromPeer.PeerId : 0,
            FilterSenderChannelId = fromPeer?.PeerType == PeerType.Channel ? fromPeer.PeerId : 0,
            SavedPeerId = savedPeer,
            SavedReaction = null,
            GeneralTopic = generalTopic,
            TopMsgId = obj.TopMsgId ?? 0
        });

        // hash covers the returned message ids so unchanged result sets can be short-circuited.
        // See https://corefork.telegram.org/api/offsets#hash-generation
        if (obj.Hash != 0)
        {
            var hash = VectorHashHelper.ComputeHash(getMessageOutput.MessageList.Select(m => (long)m.MessageId));
            if (hash == obj.Hash)
            {
                return new TMessagesNotModified { Count = getMessageOutput.TotalCount ?? getMessageOutput.MessageList.Count };
            }
        }

        return await getHistoryConverterService.ToMessagesResponseAsync(input, getMessageOutput);
    }

    private async Task<IMessages> SearchSavedMessagesAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestSearch obj,
        MessageSearch search,
        List<MessageType> messageTypes,
        bool isPinned,
        Peer? savedPeer,
        TVector<IReaction>? savedReactions,
        int limit)
    {
        var userId = input.UserId;
        var fb = Builders<BsonDocument>.Filter;
        var filter = SavedDialogAppService.BuildSavedMessagesMongoFilter(userId);

        if (isPinned)
        {
            filter &= fb.Eq("Pinned", true);
        }
        else if (messageTypes.Count > 0)
        {
            filter &= fb.In("MessageType", messageTypes.Select(t => (int)t));
        }

        if (obj.MinDate > 0)
        {
            filter &= fb.Gte("Date", obj.MinDate);
        }

        if (obj.MaxDate > 0)
        {
            filter &= fb.Lte("Date", obj.MaxDate);
        }

        if (savedReactions is { Count: > 0 })
        {
            filter &= fb.Exists("Reactions.0");
        }

        var normalizedSavedPeer = savedPeer != null
            ? SavedMessagesHelper.NormalizeSavedPeer(savedPeer, userId)
            : null;

        HashSet<string>? requiredTagKeys = null;
        if (savedReactions is { Count: > 0 })
        {
            requiredTagKeys = savedReactions
                .Where(r => r is TReactionEmoji or TReactionCustomEmoji)
                .Select(SavedReactionTagAppService.GetCanonicalKey)
                .ToHashSet(StringComparer.Ordinal);

            if (requiredTagKeys.Count == 0)
            {
                return new TMessages { Chats = [], Messages = [], Users = [], Topics = [] };
            }
        }

        var projection = Builders<BsonDocument>.Projection
            .Include("MessageId")
            .Include("Date")
            .Include("EditDate")
            .Include("ToPeerType")
            .Include("ToPeerId")
            .Include("SavedPeerId")
            .Include("FwdHeader")
            .Include("Reactions")
            .Include("Message")
            .Include("EncryptedData");

        var pattern = search.TextPattern();
        var docs = await MessageSearchPipeline.Match(mongoDatabase, filter, search.Mode, userId)
            .Project(projection)
            .ToListAsync();

        var matchedEntries = new List<SavedDialogAppService.SavedMessageEntry>(docs.Count);
        foreach (var doc in docs)
        {
            var messageId = doc.TryGetValue("MessageId", out var midVal) && midVal.IsInt32 ? midVal.AsInt32 : 0;
            var date = doc.TryGetValue("Date", out var dateVal) && dateVal.IsInt32 ? dateVal.AsInt32 : 0;
            var editDate = doc.TryGetValue("EditDate", out var edVal) && edVal.IsInt32 ? edVal.AsInt32 : (int?)null;
            var toPeerType = doc.TryGetValue("ToPeerType", out var tptVal) && tptVal.IsInt32 ? (PeerType)tptVal.AsInt32 : PeerType.Self;
            var toPeerId = doc.TryGetValue("ToPeerId", out var tpiVal) && tpiVal.IsInt64 ? tpiVal.AsInt64 : userId;

            var sp = doc.TryGetValue("SavedPeerId", out var spVal) && spVal.IsBsonDocument
                ? SavedDialogAppService.ReadPeer(spVal.AsBsonDocument)
                : null;
            var fwd = doc.TryGetValue("FwdHeader", out var fwdVal) && fwdVal.IsBsonDocument
                ? SavedDialogAppService.ReadMinimalFwdHeader(fwdVal.AsBsonDocument)
                : null;
            var effectivePeer = SavedMessagesHelper.ResolveEffectiveSavedPeer(userId, sp, fwd);

            if (normalizedSavedPeer != null &&
                (effectivePeer.PeerType != normalizedSavedPeer.PeerType || effectivePeer.PeerId != normalizedSavedPeer.PeerId))
            {
                continue;
            }

            if (requiredTagKeys != null && !DocumentMatchesAnyTag(doc, requiredTagKeys))
            {
                continue;
            }

            if (pattern != null || search.Text.Length >= MinTextSearchLength)
            {
                var text = doc.TryGetValue("Message", out var msgVal) && msgVal.IsString ? msgVal.AsString : string.Empty;
                if (string.IsNullOrEmpty(text) &&
                    doc.TryGetValue("EncryptedData", out var encVal) &&
                    encVal.IsBsonBinaryData &&
                    encVal.AsBsonBinaryData.Bytes.Length > 0)
                {
                    text = messageEncryptionHelper.Decrypt(userId, messageId, encVal.AsBsonBinaryData.Bytes);
                }

                if (string.IsNullOrEmpty(text) || !(pattern?.IsMatch(text) ?? text.Contains(search.Text, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
            }

            matchedEntries.Add(new SavedDialogAppService.SavedMessageEntry(
                messageId, date, editDate, toPeerType, toPeerId, effectivePeer, HasReactions: requiredTagKeys != null));
        }

        matchedEntries.Sort((a, b) => b.MessageId.CompareTo(a.MessageId));
        var totalCount = matchedEntries.Count;

        var pageIds = SavedDialogAppService.SliceHistory(
            matchedEntries,
            obj.OffsetId,
            offsetDate: 0,
            obj.AddOffset,
            limit,
            obj.MaxId,
            obj.MinId,
            out var hasMore);

        if (obj.Hash != 0)
        {
            var hash = VectorHashHelper.ComputeHash(pageIds.Select(id => (long)id));
            if (hash == obj.Hash)
            {
                return new TMessagesNotModified { Count = totalCount };
            }
        }

        if (pageIds.Count == 0)
        {
            return new TMessages
            {
                Chats = new TVector<IChat>(),
                Messages = new TVector<IMessage>(),
                Users = new TVector<IUser>(),
                Topics = new TVector<IForumTopic>()
            };
        }

        var loaded = await queryProcessor.ProcessAsync(new GetMessagesQuery(
            userId,
            MessageType.Unknown,
            null,
            pageIds,
            0,
            pageIds.Count,
            null,
            null,
            userId,
            0));

        var byId = loaded.ToDictionary(m => m.MessageId);
        var ordered = pageIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();

        var extraUsers = new HashSet<long> { userId };
        var extraChannels = new HashSet<long>();
        if (normalizedSavedPeer != null)
        {
            if (normalizedSavedPeer.PeerType == PeerType.Channel)
            {
                extraChannels.Add(normalizedSavedPeer.PeerId);
            }
            else if (normalizedSavedPeer.PeerType is PeerType.User or PeerType.Self)
            {
                extraUsers.Add(normalizedSavedPeer.PeerId);
            }
        }

        var output = await messageAppService.BuildMessageOutputAsync(
            userId,
            ordered,
            ordered.Count + 1,
            extraUsers,
            extraChannels,
            hasMoreData: false);

        var converted = await getHistoryConverterService.ToMessagesResponseAsync(input, output);
        var (messageList, chatList, userList) = GetSavedDialogsHandler.ExtractMessages(converted);

        if (hasMore || totalCount > messageList.Count)
        {
            return new TMessagesSlice
            {
                Count = totalCount,
                Inexact = false,
                Messages = [.. messageList],
                Chats = [.. chatList],
                Users = [.. userList],
                Topics = new TVector<IForumTopic>()
            };
        }

        return new TMessages
        {
            Messages = [.. messageList],
            Chats = [.. chatList],
            Users = [.. userList],
            Topics = new TVector<IForumTopic>()
        };
    }

    private static bool DocumentMatchesAnyTag(BsonDocument doc, HashSet<string> requiredTagKeys)
    {
        if (!doc.TryGetValue("Reactions", out var reactionsVal) || !reactionsVal.IsBsonArray)
        {
            return false;
        }

        foreach (var item in reactionsVal.AsBsonArray)
        {
            if (item is not BsonDocument rxDoc)
            {
                continue;
            }

            if (rxDoc.TryGetValue("CustomEmojiDocumentId", out var customIdVal) && !customIdVal.IsBsonNull)
            {
                var docId = customIdVal.IsInt64 ? customIdVal.AsInt64 : customIdVal.IsInt32 ? customIdVal.AsInt32 : 0L;
                if (docId > 0 && requiredTagKeys.Contains($"custom:{docId}"))
                {
                    return true;
                }
            }

            if (rxDoc.TryGetValue("Emoticon", out var emoVal) && emoVal.IsString && !string.IsNullOrEmpty(emoVal.AsString))
            {
                var key = $"emoji:{SavedReactionTagAppService.RemoveEmojiSelectors(emoVal.AsString)}";
                if (requiredTagKeys.Contains(key))
                {
                    return true;
                }
            }

            if (rxDoc.TryGetValue("Reaction", out var nestedVal) && nestedVal.IsBsonDocument)
            {
                var nested = nestedVal.AsBsonDocument;
                if (nested.TryGetValue("DocumentId", out var ndVal) && !ndVal.IsBsonNull)
                {
                    var docId = ndVal.IsInt64 ? ndVal.AsInt64 : ndVal.IsInt32 ? ndVal.AsInt32 : 0L;
                    if (docId > 0 && requiredTagKeys.Contains($"custom:{docId}"))
                    {
                        return true;
                    }
                }

                if (nested.TryGetValue("Emoticon", out var neVal) && neVal.IsString && !string.IsNullOrEmpty(neVal.AsString))
                {
                    var key = $"emoji:{SavedReactionTagAppService.RemoveEmojiSelectors(neVal.AsString)}";
                    if (requiredTagKeys.Contains(key))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static int NormalizeLimit(int limit)
    {
        return limit <= 0 ? 20 : Math.Min(limit, MaxSearchLimit);
    }
}
