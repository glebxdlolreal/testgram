using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Converters.ConverterServices.Messages;
using MyTelegram.Messenger.Services;
using RequestGetMessages = MyTelegram.Schema.Messages.RequestGetMessages;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Returns the list of messages by their IDs, supporting <c>inputMessageID</c>,
/// <c>inputMessageReplyTo</c>, <c>inputMessagePinned</c>, and <c>inputMessageCallbackQuery</c>.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getMessages"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class GetMessagesHandler(
    IMessageAppService messageAppService,
    IGetHistoryConverterService getHistoryConverterService,
    IQueryProcessor? queryProcessor = null,
    IMongoDatabase? mongoDatabase = null)
    : RpcResultObjectHandler<RequestGetMessages, Schema.Messages.IMessages>
{
    private const int MaxMessagesPerRequest = 200;
    private const string MessagesCollectionName = "eventflow-messagereadmodel";
    private const string PendingCallbackQueriesCollection = "pending_callback_queries";

    protected override async Task<IMessages> HandleCoreAsync(IRequestInput input, RequestGetMessages obj)
    {
        if (obj.Id == null || obj.Id.Count == 0)
        {
            return EmptyMessages();
        }

        var range = MessageRangeContext.CurrentRange;
        var selfIdList = new List<int>();
        var selfIdSet = new HashSet<int>();
        var replyToSourceIds = new List<int>();
        var needPinned = false;
        var callbackQueries = new List<TInputMessageCallbackQuery>();

        void AddSelfId(int id)
        {
            if (id <= 0)
            {
                return;
            }

            if (range != null && !range.Contains(id))
            {
                return;
            }

            if (selfIdSet.Add(id))
            {
                selfIdList.Add(id);
            }
        }

        foreach (var inputMessage in obj.Id)
        {
            switch (inputMessage)
            {
                case TInputMessageID inputMessageId:
                    AddSelfId(inputMessageId.Id);
                    break;

                case TInputMessageReplyTo inputMessageReplyTo when inputMessageReplyTo.Id > 0:
                    replyToSourceIds.Add(inputMessageReplyTo.Id);
                    break;

                case TInputMessagePinned:
                    needPinned = true;
                    break;

                case TInputMessageCallbackQuery inputCallbackQuery:
                    callbackQueries.Add(inputCallbackQuery);
                    break;
            }
        }

        // Resolve TInputMessageReplyTo in a single batch query.
        if (replyToSourceIds.Count > 0 && queryProcessor != null)
        {
            var distinctReplySources = replyToSourceIds.Distinct().ToList();
            var sourceMessages = await queryProcessor.ProcessAsync(
                new GetMessagesByOwnerAndMessageIdListQuery(input.UserId, distinctReplySources));
            foreach (var source in sourceMessages)
            {
                if (source.ReplyToMsgId is > 0 and var replyTargetId)
                {
                    AddSelfId(replyTargetId);
                }
            }
        }

        // Resolve TInputMessagePinned from the user's personal mailbox (preferring Saved Messages,
        // then falling back to the most recent pinned message owned by the caller).
        if (needPinned && mongoDatabase != null)
        {
            var pinnedMsgId = await ResolvePinnedMessageIdAsync(input.UserId, range);
            if (pinnedMsgId > 0)
            {
                AddSelfId(pinnedMsgId);
            }
        }

        // Resolve TInputMessageCallbackQuery for bots via pending_callback_queries.
        var externalFetches = new Dictionary<long, (Peer? Peer, List<int> Ids)>();
        if (callbackQueries.Count > 0 && mongoDatabase != null)
        {
            await ResolveCallbackQueriesAsync(input.UserId, callbackQueries, AddSelfId, externalFetches);
        }

        if (selfIdList.Count == 0 && externalFetches.Count == 0)
        {
            return EmptyMessages();
        }

        var outputs = new List<GetMessageOutput>();
        if (selfIdList.Count > 0)
        {
            var limit = Math.Max(50, Math.Min(MaxMessagesPerRequest, selfIdList.Count));
            var selfOutput = await messageAppService.GetMessagesAsync(
                new GetMessagesInput(input.UserId, input.UserId, selfIdList, null) { Limit = limit });
            outputs.Add(selfOutput);
        }

        foreach (var (ownerPeerId, (peer, ids)) in externalFetches)
        {
            var distinctIds = ids.Distinct().ToList();
            if (distinctIds.Count == 0)
            {
                continue;
            }

            var limit = Math.Max(50, Math.Min(MaxMessagesPerRequest, distinctIds.Count));
            var extOutput = await messageAppService.GetMessagesAsync(
                new GetMessagesInput(input.UserId, ownerPeerId, distinctIds, peer) { Limit = limit });
            outputs.Add(extOutput);
        }

        var combined = outputs.Count == 1 ? outputs[0] : MergeOutputs(input.UserId, outputs);
        return await getHistoryConverterService.ToMessagesResponseAsync(input, combined);
    }

    private async Task<int> ResolvePinnedMessageIdAsync(long userId, MessageRangeScope? range)
    {
        var collection = mongoDatabase!.GetCollection<BsonDocument>(MessagesCollectionName);
        var fb = Builders<BsonDocument>.Filter;
        var baseFilters = new List<FilterDefinition<BsonDocument>>
        {
            fb.Eq("OwnerPeerId", userId),
            fb.Eq("Pinned", true)
        };

        if (range is { IsFullRange: false })
        {
            baseFilters.Add(fb.Gte("MessageId", range.MinId));
            baseFilters.Add(fb.Lte("MessageId", range.MaxId));
        }

        var sort = Builders<BsonDocument>.Sort.Descending("MessageId");
        var projection = Builders<BsonDocument>.Projection.Include("MessageId");

        // Prefer a pinned message in Saved Messages (ToPeerId == userId) first.
        var savedFilter = fb.And([.. baseFilters, fb.Eq("ToPeerId", userId)]);
        var doc = await collection.Find(savedFilter).Sort(sort).Project(projection).FirstOrDefaultAsync();
        doc ??= await collection.Find(fb.And(baseFilters)).Sort(sort).Project(projection).FirstOrDefaultAsync();

        return GetInt32(doc, "MessageId");
    }

    private async Task ResolveCallbackQueriesAsync(
        long callerUserId,
        List<TInputMessageCallbackQuery> queries,
        Action<int> addSelfId,
        Dictionary<long, (Peer? Peer, List<int> Ids)> externalFetches)
    {
        var queryIds = queries.Where(q => q.QueryId != 0).Select(q => q.QueryId).Distinct().ToList();
        if (queryIds.Count == 0)
        {
            return;
        }

        var collection = mongoDatabase!.GetCollection<BsonDocument>(PendingCallbackQueriesCollection);
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.In("query_id", queryIds),
            Builders<BsonDocument>.Filter.Eq("bot_id", callerUserId));

        var docs = await collection.Find(filter).ToListAsync();
        var byQueryId = new Dictionary<long, BsonDocument>();
        foreach (var doc in docs)
        {
            var qid = GetInt64(doc, "query_id");
            if (qid != 0)
            {
                byQueryId[qid] = doc;
            }
        }

        foreach (var cb in queries)
        {
            if (!byQueryId.TryGetValue(cb.QueryId, out var doc))
            {
                continue;
            }

            var storedMsgId = GetInt32(doc, "msg_id");
            if (cb.Id > 0 && storedMsgId > 0 && cb.Id != storedMsgId)
            {
                continue;
            }

            var resolvedMsgId = storedMsgId > 0 ? storedMsgId : cb.Id;
            if (resolvedMsgId <= 0)
            {
                continue;
            }

            var peerId = GetInt64(doc, "peer_id");
            var userId = GetInt64(doc, "user_id");

            if (peerId >= MyTelegramConsts.ChannelInitId)
            {
                AddExternal(externalFetches, peerId, new Peer(PeerType.Channel, peerId), resolvedMsgId);
            }
            else if (userId > 0 && userId != callerUserId)
            {
                AddExternal(externalFetches, userId, null, resolvedMsgId);
            }
            else
            {
                addSelfId(resolvedMsgId);
            }
        }
    }

    private static void AddExternal(
        Dictionary<long, (Peer? Peer, List<int> Ids)> externalFetches,
        long ownerPeerId,
        Peer? peer,
        int msgId)
    {
        if (!externalFetches.TryGetValue(ownerPeerId, out var entry))
        {
            entry = (peer, []);
            externalFetches[ownerPeerId] = entry;
        }

        entry.Ids.Add(msgId);
    }

    private static GetMessageOutput MergeOutputs(long selfUserId, List<GetMessageOutput> outputs)
    {
        var channels = new Dictionary<long, IChannelReadModel>();
        var channelMembers = new List<IChannelMemberReadModel>();
        var chats = new List<IChatReadModel>();
        var contacts = new List<IContactReadModel>();
        var joinedChannelIds = new HashSet<long>();
        var messages = new List<IMessageReadModel>();
        var seenMessageKeys = new HashSet<string>(StringComparer.Ordinal);
        var privacies = new List<IPrivacyReadModel>();
        var users = new Dictionary<long, IUserReadModel>();
        var photos = new Dictionary<long, IPhotoReadModel>();
        var polls = new Dictionary<long, IPollReadModel>();
        var chosenPollOptions = new List<IPollAnswerVoterReadModel>();
        var reactions = new List<IUserReactionReadModel>();
        var pts = 0;

        foreach (var o in outputs)
        {
            foreach (var c in o.ChannelList) channels[c.ChannelId] = c;
            channelMembers.AddRange(o.ChannelMemberList);
            chats.AddRange(o.ChatList);
            contacts.AddRange(o.ContactList);
            foreach (var id in o.JoinedChannelIdList) joinedChannelIds.Add(id);
            foreach (var m in o.MessageList)
            {
                if (seenMessageKeys.Add($"{m.OwnerPeerId}:{m.MessageId}"))
                {
                    messages.Add(m);
                }
            }
            privacies.AddRange(o.PrivacyList);
            foreach (var u in o.UserList) users[u.UserId] = u;
            foreach (var p in o.PhotoList) photos[p.PhotoId] = p;
            if (o.PollList != null)
            {
                foreach (var p in o.PollList) polls[p.PollId] = p;
            }
            if (o.ChosenPollOptions != null) chosenPollOptions.AddRange(o.ChosenPollOptions);
            reactions.AddRange(o.UserReactionList);
            pts = Math.Max(pts, o.Pts);
        }

        return new GetMessageOutput(
            channels.Values.ToList(),
            channelMembers,
            chats,
            contacts,
            joinedChannelIds.ToList(),
            messages,
            privacies,
            users.Values.ToList(),
            photos.Values.ToList(),
            polls.Values.ToList(),
            chosenPollOptions,
            reactions,
            hasMoreData: false,
            isSearchGlobal: false,
            pts: pts,
            selfUserId: selfUserId,
            limit: Math.Max(50, Math.Min(MaxMessagesPerRequest, messages.Count)),
            offsetInfo: null);
    }

    private static TMessages EmptyMessages() => new()
    {
        Chats = [],
        Messages = [],
        Users = [],
        Topics = []
    };

    private static int GetInt32(BsonDocument? doc, string name) => (int)GetInt64(doc, name);

    private static long GetInt64(BsonDocument? doc, string name)
    {
        if (doc == null || !doc.TryGetValue(name, out var value) || value.IsBsonNull)
        {
            return 0;
        }

        return value.BsonType switch
        {
            BsonType.Int64 => value.AsInt64,
            BsonType.Int32 => value.AsInt32,
            BsonType.Double => (long)value.AsDouble,
            _ => 0
        };
    }
}
