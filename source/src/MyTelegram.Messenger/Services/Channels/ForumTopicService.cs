using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Dialog;
using MyTelegram.Domain.Aggregates.Updates;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Discussion;
using MyTelegram.Messenger.Services.Mentions;

namespace MyTelegram.Messenger.Services.Channels;

/// <summary>
/// Shared forum topic operations serving both modern <c>messages.*ForumTopic*</c> /
/// <c>messages.deleteTopicHistory</c> and legacy <c>channels.*ForumTopic*</c> /
/// <c>channels.deleteTopicHistory</c> RPCs.
/// See https://corefork.telegram.org/api/forum
/// </summary>
public interface IForumTopicService
{
    Task<long> ResolvePeerToChannelIdAsync(IRequestInput input, IInputPeer? inputPeer);

    Task<IUpdates> CreateForumTopicAsync(
        IRequestInput input,
        long channelId,
        string title,
        int? iconColor,
        long? iconEmojiId,
        long randomId,
        IInputPeer? sendAs,
        bool titleMissing);

    Task<IUpdates> EditForumTopicAsync(
        IRequestInput input,
        long channelId,
        int topicId,
        string? title,
        long? iconEmojiId,
        bool? closed,
        bool? hidden);

    Task<IForumTopics> GetForumTopicsAsync(
        IRequestInput input,
        long channelId,
        string? q,
        int offsetDate,
        int offsetId,
        int offsetTopic,
        int limit,
        long? iconEmojiId = null,
        bool? closed = null);

    Task<IForumTopics> GetForumTopicsByIdAsync(
        IRequestInput input,
        long channelId,
        IEnumerable<int> topicIds);

    Task<IAffectedHistory> DeleteTopicHistoryAsync(
        IRequestInput input,
        long channelId,
        int topMsgId);

    Task<IUpdates> UpdatePinnedForumTopicAsync(
        IRequestInput input,
        long channelId,
        int topicId,
        bool pinned);

    Task<IUpdates> ReorderPinnedForumTopicsAsync(
        IRequestInput input,
        long channelId,
        IList<int> order,
        bool force);
}

public sealed class ForumTopicService(
    IMongoDatabase mongoDatabase,
    IAccessHashHelper2 accessHashHelper2,
    IFromMessagePeerResolver fromMessagePeerResolver,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IMessageAppService messageAppService,
    IQueryProcessor queryProcessor,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IPtsHelper ptsHelper,
    IThreadReadStateService threadReadStateService,
    IMentionReadStateService mentionReadStateService,
    IMentionCleanupService mentionCleanupService,
    IDraftConverterService draftConverterService,
    IMessageConverterService messageConverterService,
    IChatConverterService chatConverterService,
    IUserConverterService userConverterService,
    IObjectMessageSender objectMessageSender,
    IAppConfigHelper? appConfigHelper = null)
    : IForumTopicService, ITransientDependency
{
    private const int MinSearchQueryLength = 2;
    private const int MaxLimit = 100;
    private const int MaxTitleLength = 128;

    public async Task<long> ResolvePeerToChannelIdAsync(IRequestInput input, IInputPeer? inputPeer)
    {
        switch (inputPeer)
        {
            case TInputPeerChannel inputPeerChannel:
                if (inputPeerChannel.ChannelId <= 0)
                {
                    RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                }

                await accessHashHelper2.CheckAccessHashAsync(input, inputPeerChannel);
                return inputPeerChannel.ChannelId;

            case TInputPeerChannelFromMessage fromMessage:
                return await fromMessagePeerResolver.ResolveChannelIdAsync(
                    input,
                    fromMessage.Peer,
                    fromMessage.MsgId,
                    fromMessage.ChannelId);

            default:
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                return 0;
        }
    }

    public async Task<IUpdates> CreateForumTopicAsync(
        IRequestInput input,
        long channelId,
        string title,
        int? iconColor,
        long? iconEmojiId,
        long randomId,
        IInputPeer? sendAs,
        bool titleMissing)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Length > MaxTitleLength)
        {
            RpcErrors.RpcErrors400.TopicTitleEmpty.ThrowRpcError();
        }

        var channelReadModel = await channelAppService.GetAsync((long?)channelId);
        if (channelReadModel == null || channelReadModel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        if (!channelReadModel.Forum)
        {
            RpcErrors.RpcErrors400.ChannelForumMissing.ThrowRpcError();
        }

        // Admins with manage_topics can always create; members can create if default banned rights allow ManageTopics.
        var canCreate = await channelAdminRightsChecker.HasChatAdminRightAsync(channelId, input.UserId, p => p.ManageTopics);
        if (!canCreate)
        {
            var defaultRights = channelReadModel.DefaultBannedRights ?? ChatBannedRights.CreateDefaultBannedRights();
            if (!defaultRights.ManageTopics && await channelAppService.IsChannelMemberAsync(input.UserId, channelId))
            {
                canCreate = true;
            }
        }

        if (!canCreate)
        {
            RpcErrors.RpcErrors403.ChatWriteForbidden.ThrowRpcError();
        }

        var topicId = await idGenerator.NextIdAsync(IdType.MessageId, channelId);
        if (topicId <= ForumTopicHelper.GeneralTopicId)
        {
            topicId = await idGenerator.NextIdAsync(IdType.MessageId, channelId);
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var effectiveIconColor = iconColor ?? ForumTopicHelper.DefaultIconColor;

        var topicsCol = mongoDatabase.GetCollection<BsonDocument>("forum_topics");
        var topicDoc = new BsonDocument
        {
            ["_id"] = $"topic-{channelId}-{topicId}",
            ["ChannelId"] = channelId,
            ["TopicId"] = topicId,
            ["Title"] = title,
            ["IconColor"] = effectiveIconColor,
            ["IconEmojiId"] = iconEmojiId ?? 0L,
            ["CreatorId"] = input.UserId,
            ["Date"] = now,
            ["Closed"] = false,
            ["Hidden"] = false,
            ["Pinned"] = false,
            ["Short"] = sendAs != null,
            ["TopMessageId"] = topicId,
            ["TitleMissing"] = titleMissing
        };

        await topicsCol.InsertOneAsync(topicDoc);

        var forumTopic = ForumTopicHelper.ToForumTopic(topicDoc, channelId, input.UserId);
        await AdminLogHelper.LogCreateTopic(mongoDatabase, channelId, input.UserId, forumTopic);

        var action = new TMessageActionTopicCreate
        {
            Title = title,
            IconColor = effectiveIconColor,
            IconEmojiId = iconEmojiId,
            TitleMissing = titleMissing
        };

        var sendInput = new SendMessageInput(
            input.ToRequestInfo() with { ReqMsgId = 0 },
            input.UserId,
            new Peer(PeerType.Channel, channelId),
            string.Empty,
            randomId,
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: action,
            topMsgId: topicId,
            messageId: topicId
        );

        await messageAppService.SendMessageAsync([sendInput]);

        return new TUpdates
        {
            Users = new TVector<IUser>(),
            Updates = new TVector<IUpdate>
            {
                new TUpdateMessageID
                {
                    Id = topicId,
                    RandomId = randomId
                }
            },
            Chats = new TVector<IChat>(),
            Date = now,
            Seq = 0
        };
    }

    public async Task<IUpdates> EditForumTopicAsync(
        IRequestInput input,
        long channelId,
        int topicId,
        string? title,
        long? iconEmojiId,
        bool? closed,
        bool? hidden)
    {
        if (!await channelAdminRightsChecker.HasChatAdminRightAsync(channelId, input.UserId, p => p.ManageTopics))
        {
            RpcErrors.RpcErrors400.ChatAdminRequired.ThrowRpcError();
        }

        if (hidden.HasValue && topicId != ForumTopicHelper.GeneralTopicId)
        {
            RpcErrors.RpcErrors400.TopicIdInvalid.ThrowRpcError();
        }

        if (title != null && (string.IsNullOrWhiteSpace(title) || title.Length > MaxTitleLength))
        {
            RpcErrors.RpcErrors400.TopicTitleEmpty.ThrowRpcError();
        }

        var topicsCol = mongoDatabase.GetCollection<BsonDocument>("forum_topics");
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("ChannelId", channelId),
            Builders<BsonDocument>.Filter.Eq("TopicId", topicId)
        );

        var topic = await topicsCol.Find(filter).FirstOrDefaultAsync();
        if (topic == null)
        {
            RpcErrors.RpcErrors400.TopicIdInvalid.ThrowRpcError();
            return null!;
        }

        var currentTitle = ForumTopicHelper.GetString(topic, "Title", string.Empty);
        var currentIconEmojiId = ForumTopicHelper.GetInt64(topic, "IconEmojiId", 0L);
        var currentClosed = ForumTopicHelper.GetBoolean(topic, "Closed", false);
        var currentHidden = ForumTopicHelper.GetBoolean(topic, "Hidden", false);

        var newTitle = title ?? currentTitle;
        var newIconEmojiId = iconEmojiId ?? currentIconEmojiId;
        var newClosed = closed ?? currentClosed;
        var newHidden = hidden ?? currentHidden;

        if (newTitle == currentTitle &&
            newIconEmojiId == currentIconEmojiId &&
            newClosed == currentClosed &&
            newHidden == currentHidden)
        {
            RpcErrors.RpcErrors400.TopicNotModified.ThrowRpcError();
        }

        var update = Builders<BsonDocument>.Update
            .Set("Title", newTitle)
            .Set("IconEmojiId", newIconEmojiId)
            .Set("Closed", newClosed)
            .Set("Hidden", newHidden);

        await topicsCol.UpdateOneAsync(filter, update);

        var prevTopic = ForumTopicHelper.ToForumTopic(topic, channelId, input.UserId);
        var updatedDoc = (BsonDocument)topic.Clone();
        updatedDoc["Title"] = newTitle;
        updatedDoc["IconEmojiId"] = newIconEmojiId;
        updatedDoc["Closed"] = newClosed;
        updatedDoc["Hidden"] = newHidden;
        var newTopic = ForumTopicHelper.ToForumTopic(updatedDoc, channelId, input.UserId);

        await AdminLogHelper.LogEditTopic(mongoDatabase, channelId, input.UserId, prevTopic, newTopic);

        var action = new TMessageActionTopicEdit();
        if (newTitle != currentTitle)
        {
            action.Title = newTitle;
        }

        if (newIconEmojiId != currentIconEmojiId)
        {
            action.IconEmojiId = newIconEmojiId;
        }

        if (newClosed != currentClosed)
        {
            action.Closed = newClosed;
        }

        if (newHidden != currentHidden)
        {
            action.Hidden = newHidden;
        }

        var sendInput = new SendMessageInput(
            input.ToRequestInfo() with { ReqMsgId = 0 },
            input.UserId,
            new Peer(PeerType.Channel, channelId),
            string.Empty,
            Random.Shared.NextInt64(),
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: action,
            topMsgId: topicId
        );

        await messageAppService.SendMessageAsync([sendInput]);

        return new TUpdates
        {
            Updates = new TVector<IUpdate>(),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Seq = 0
        };
    }

    public async Task<IForumTopics> GetForumTopicsAsync(
        IRequestInput input,
        long channelId,
        string? q,
        int offsetDate,
        int offsetId,
        int offsetTopic,
        int limit,
        long? iconEmojiId = null,
        bool? closed = null)
    {
        var channelReadModel = await channelAppService.GetAsync((long?)channelId);
        if (channelReadModel == null || channelReadModel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        if (await channelAppService.SendRpcErrorIfNoReadAccessAsync(input, channelReadModel))
        {
            return null!;
        }

        var topicsCol = mongoDatabase.GetCollection<BsonDocument>("forum_topics");
        var filterBuilder = Builders<BsonDocument>.Filter;
        var filter = filterBuilder.Eq("ChannelId", channelId);
        var trimmedQuery = q?.Trim() ?? string.Empty;

        if (trimmedQuery.Length is > 0 and < MinSearchQueryLength)
        {
            RpcErrors.RpcErrors400.QueryTooShort.ThrowRpcError();
        }

        if (trimmedQuery.Length > 0)
        {
            filter &= filterBuilder.Regex("Title", new BsonRegularExpression(Regex.Escape(trimmedQuery), "i"));
        }

        if (iconEmojiId.HasValue)
        {
            filter &= filterBuilder.Eq("IconEmojiId", iconEmojiId.Value);
        }

        if (closed.HasValue)
        {
            filter &= closed.Value ? filterBuilder.Eq("Closed", true) : filterBuilder.Ne("Closed", true);
        }

        var topics = await ResolveTopicActivityAsync(channelId, await topicsCol.Find(filter).ToListAsync());
        var ordered = topics.OrderByDescending(t => t.Pinned)
            .ThenByDescending(t => t.PinOrder)
            .ThenByDescending(t => t.LastDate)
            .ThenByDescending(t => t.LastId)
            .ThenByDescending(t => t.TopicId)
            .ToList();

        var effectiveLimit = limit > 0 ? Math.Min(limit, MaxLimit) : MaxLimit;
        var page = AfterOffset(ordered, offsetDate, offsetId, offsetTopic).Take(effectiveLimit).ToList();
        return await BuildForumTopicsResponseAsync(input, channelReadModel, page, ordered.Count);
    }

    private static IEnumerable<TopicActivity> AfterOffset(List<TopicActivity> topics, int date, int id, int topicId)
    {
        if (date <= 0 && id <= 0 && topicId <= 0) return topics;

        var index = topics.FindIndex(t => t.TopicId == topicId);
        if (index >= 0)
        {
            var anchor = topics[index];
            if (anchor.Pinned || ((date <= 0 || anchor.LastDate == date) && (id <= 0 || anchor.LastId == id)))
                return topics.Skip(index + 1);
        }

        return topics.Where(t =>
        {
            if (t.TopicId == topicId || (t.Pinned && (topicId > 0 || id > 0))) return false;
            if (date > 0 && t.LastDate != date) return t.LastDate < date;
            if (id > 0 && t.LastId != id) return t.LastId < id;
            return topicId > 0 && t.TopicId < topicId;
        });
    }

    public async Task<IForumTopics> GetForumTopicsByIdAsync(
        IRequestInput input,
        long channelId,
        IEnumerable<int> topicIds)
    {
        var channelReadModel = await channelAppService.GetAsync((long?)channelId);
        if (channelReadModel == null || channelReadModel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        if (await channelAppService.SendRpcErrorIfNoReadAccessAsync(input, channelReadModel))
        {
            return null!;
        }

        var requestedIds = topicIds.Distinct().ToList();
        if (requestedIds.Count == 0)
        {
            var pts = await GetChannelPtsAsync(channelReadModel);
            return new TForumTopics
            {
                Count = 0,
                OrderByCreateDate = false,
                Topics = new TVector<IForumTopic>(),
                Messages = new TVector<IMessage>(),
                Chats = new TVector<IChat>(),
                Users = new TVector<IUser>(),
                Pts = pts
            };
        }

        var topicsCol = mongoDatabase.GetCollection<BsonDocument>("forum_topics");
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("ChannelId", channelId),
            Builders<BsonDocument>.Filter.In("TopicId", requestedIds)
        );

        var topicDocs = await topicsCol.Find(filter).ToListAsync();
        var byId = topicDocs.ToDictionary(ForumTopicHelper.GetTopicId);
        var orderedDocs = new List<BsonDocument>();
        foreach (var id in requestedIds)
        {
            if (byId.TryGetValue(id, out var doc))
            {
                orderedDocs.Add(doc);
            }
        }

        var topics = await ResolveTopicActivityAsync(channelId, orderedDocs);
        return await BuildForumTopicsResponseAsync(input, channelReadModel, topics, topics.Count);
    }

    public async Task<IAffectedHistory> DeleteTopicHistoryAsync(
        IRequestInput input,
        long channelId,
        int topMsgId)
    {
        if (!await channelAdminRightsChecker.HasChatAdminRightAsync(channelId, input.UserId, p => p.ManageTopics))
        {
            RpcErrors.RpcErrors400.ChatAdminRequired.ThrowRpcError();
        }

        if (topMsgId <= ForumTopicHelper.GeneralTopicId)
        {
            RpcErrors.RpcErrors400.TopicIdInvalid.ThrowRpcError();
        }

        var topicsCol = mongoDatabase.GetCollection<BsonDocument>("forum_topics");
        var topicFilter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("ChannelId", channelId),
            Builders<BsonDocument>.Filter.Eq("TopicId", topMsgId)
        );

        var topic = await topicsCol.Find(topicFilter).FirstOrDefaultAsync();
        if (topic == null)
        {
            RpcErrors.RpcErrors400.TopicIdInvalid.ThrowRpcError();
            return null!;
        }

        // Find messages belonging to this topic from the read model (read-only query; never raw-delete eventflow-*).
        var messagesCol = mongoDatabase.GetCollection<BsonDocument>("eventflow-messagereadmodel");
        var messageFilter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("OwnerPeerId", channelId),
            Builders<BsonDocument>.Filter.Or(
                Builders<BsonDocument>.Filter.Eq("TopMsgId", topMsgId),
                Builders<BsonDocument>.Filter.Eq("ReplyToMsgId", topMsgId),
                Builders<BsonDocument>.Filter.Eq("MessageId", topMsgId)
            )
        );

        var pageSize = MyTelegramConsts.ClearHistoryDefaultPageSize;
        var batchDocs = await messagesCol
            .Find(messageFilter)
            .Sort(Builders<BsonDocument>.Sort.Descending("MessageId"))
            .Limit(pageSize + 1)
            .Project(Builders<BsonDocument>.Projection.Include("MessageId"))
            .ToListAsync();

        var hasMore = batchDocs.Count > pageSize;
        var messageIds = batchDocs
            .Take(pageSize)
            .Select(d => ForumTopicHelper.GetInt32(d, "MessageId", 0))
            .Where(id => id > 0)
            .Distinct()
            .ToList();

        var pts = await GetChannelPtsAsync(await channelAppService.GetAsync((long?)channelId));
        var ptsCount = 0;

        if (messageIds.Count > 0)
        {
            var readModels = await queryProcessor.ProcessAsync(
                new GetMessagesByOwnerAndMessageIdListQuery(channelId, messageIds));
            if (readModels.Count > 0)
            {
                await mentionCleanupService.OnMessagesDeletedAsync(readModels);
            }

            // Delete each message through EventFlow's MessageAggregate (never mutating eventflow-* directly).
            var baseReqInfo = input.ToRequestInfo() with { ReqMsgId = 0 };
            foreach (var msgId in messageIds)
            {
                var deleteCmd = new DeleteChannelMessageCommand(
                    MessageId.Create(channelId, msgId),
                    baseReqInfo with { RequestId = Guid.NewGuid() });
                await commandBus.PublishAsync(deleteCmd);
            }

            var newTopMessageId = await queryProcessor.ProcessAsync(new GetTopMessageIdQuery(channelId, messageIds));
            await commandBus.PublishAsync(new UpdateChannelTopMessageIdCommand(ChannelId.Create(channelId), newTopMessageId));

            // Allocate durable channel PTS and broadcast TUpdateDeleteChannelMessages.
            pts = await idGenerator.NextIdAsync(IdType.Pts, channelId, messageIds.Count);
            ptsCount = messageIds.Count;
            var globalSeqNo = await idGenerator.NextLongIdAsync(IdType.GlobalSeqNo);
            await ptsHelper.IncrementPtsAsync(channelId, pts, ptsCount);

            var deleteUpdate = new TUpdateDeleteChannelMessages
            {
                ChannelId = channelId,
                Messages = new TVector<int>(messageIds),
                Pts = pts,
                PtsCount = ptsCount
            };

            var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await commandBus.PublishAsync(new CreateUpdatesCommand(
                UpdatesId.New,
                channelId,
                excludeAuthKeyId: null,
                excludeUserId: null,
                onlySendToUserId: null,
                onlySendToThisAuthKeyId: null,
                UpdatesType.Updates,
                pts,
                messageIds[0],
                now,
                globalSeqNo,
                [deleteUpdate],
                users: null,
                chats: [channelId]));

            await commandBus.PublishAsync(new UpdatePtsCommand(
                PtsId.Create(channelId),
                channelId,
                0,
                pts,
                globalSeqNo,
                0,
                messageIds[0]));

            var updates = new TUpdates
            {
                Updates = new TVector<IUpdate>(deleteUpdate),
                Users = new TVector<IUser>(),
                Chats = new TVector<IChat>(),
                Date = now,
                Seq = 0
            };

            await objectMessageSender.PushMessageToPeerAsync(
                new Peer(PeerType.Channel, channelId),
                updates,
                excludeAuthKeyId: input.PermAuthKeyId,
                pts: pts,
                globalSeqNo: globalSeqNo);
        }

        if (!hasMore)
        {
            var forumTopic = ForumTopicHelper.ToForumTopic(topic, channelId, input.UserId);
            await AdminLogHelper.LogDeleteTopic(mongoDatabase, channelId, input.UserId, forumTopic);
            await topicsCol.DeleteOneAsync(topicFilter);
        }

        return new TAffectedHistory
        {
            Pts = pts,
            PtsCount = ptsCount,
            Offset = hasMore && messageIds.Count > 0 ? messageIds.Min() : 0
        };
    }

    public async Task<IUpdates> UpdatePinnedForumTopicAsync(
        IRequestInput input,
        long channelId,
        int topicId,
        bool pinned)
    {
        if (!await channelAdminRightsChecker.HasChatAdminRightAsync(channelId, input.UserId, p => p.ManageTopics))
        {
            RpcErrors.RpcErrors400.ChatAdminRequired.ThrowRpcError();
        }

        var topicsCol = mongoDatabase.GetCollection<BsonDocument>("forum_topics");
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("ChannelId", channelId),
            Builders<BsonDocument>.Filter.Eq("TopicId", topicId)
        );

        var topic = await topicsCol.Find(filter).FirstOrDefaultAsync();
        if (topic == null)
        {
            RpcErrors.RpcErrors400.TopicIdInvalid.ThrowRpcError();
            return null!;
        }

        var currentlyPinned = ForumTopicHelper.GetBoolean(topic, "Pinned", false);
        if (currentlyPinned == pinned)
        {
            new RpcError(400, "PINNED_TOPIC_NOT_MODIFIED").ThrowRpcError();
        }

        if (pinned)
        {
            var pinnedLimit = appConfigHelper?.GetInt32Value("topics_pinned_limit", 5) ?? 5;
            if (pinnedLimit > 0)
            {
                var pinnedCount = await topicsCol.CountDocumentsAsync(Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Eq("ChannelId", channelId),
                    Builders<BsonDocument>.Filter.Eq("Pinned", true)));
                if (pinnedCount >= pinnedLimit)
                {
                    RpcErrors.RpcErrors400.PinnedDialogsTooMuch.ThrowRpcError();
                }
            }
        }

        var update = Builders<BsonDocument>.Update.Set("Pinned", pinned);
        await topicsCol.UpdateOneAsync(filter, update);

        var prevTopic = ForumTopicHelper.ToForumTopic(topic, channelId, input.UserId);
        var updatedDoc = (BsonDocument)topic.Clone();
        updatedDoc["Pinned"] = pinned;
        var newTopic = ForumTopicHelper.ToForumTopic(updatedDoc, channelId, input.UserId);
        await AdminLogHelper.LogPinTopic(mongoDatabase, channelId, input.UserId, prevTopic, newTopic);

        var updatePinnedTopic = new TUpdatePinnedForumTopic
        {
            Pinned = pinned,
            Peer = new TPeerChannel { ChannelId = channelId },
            TopicId = topicId
        };

        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(updatePinnedTopic),
            Chats = new TVector<IChat>(),
            Users = new TVector<IUser>(),
            Date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Seq = 0
        };

        // Push to caller's other sessions and all other channel participants.
        await objectMessageSender.PushMessageToPeerAsync(
            new Peer(PeerType.User, input.UserId),
            updates,
            excludeAuthKeyId: input.PermAuthKeyId);
        await objectMessageSender.PushMessageToPeerAsync(
            new Peer(PeerType.Channel, channelId),
            updates,
            excludeUserId: input.UserId);

        return updates;
    }

    public async Task<IUpdates> ReorderPinnedForumTopicsAsync(
        IRequestInput input,
        long channelId,
        IList<int> order,
        bool force)
    {
        if (!await channelAdminRightsChecker.HasChatAdminRightAsync(channelId, input.UserId, p => p.ManageTopics))
        {
            RpcErrors.RpcErrors400.ChatAdminRequired.ThrowRpcError();
        }

        var topicsCol = mongoDatabase.GetCollection<BsonDocument>("forum_topics");
        var pinnedFilter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("ChannelId", channelId),
            Builders<BsonDocument>.Filter.Eq("Pinned", true)
        );
        var existingPinnedDocs = await topicsCol.Find(pinnedFilter).ToListAsync();
        var existingPinnedIds = existingPinnedDocs.Select(ForumTopicHelper.GetTopicId).ToHashSet();

        if (!force && order.Any(id => !existingPinnedIds.Contains(id)))
        {
            RpcErrors.RpcErrors400.TopicIdInvalid.ThrowRpcError();
        }

        for (var i = 0; i < order.Count; i++)
        {
            var topicId = order[i];
            var filter = Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("ChannelId", channelId),
                Builders<BsonDocument>.Filter.Eq("TopicId", topicId)
            );
            var updateBuilder = Builders<BsonDocument>.Update.Set("PinOrder", order.Count - i);
            if (force)
            {
                updateBuilder = updateBuilder.Set("Pinned", true);
            }

            await topicsCol.UpdateOneAsync(filter, updateBuilder);
        }

        var updatePinnedTopics = new TUpdatePinnedForumTopics
        {
            Peer = new TPeerChannel { ChannelId = channelId },
            Order = new TVector<int>(order)
        };

        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(updatePinnedTopics),
            Chats = new TVector<IChat>(),
            Users = new TVector<IUser>(),
            Date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Seq = 0
        };

        // Push to caller's other sessions and all other channel participants.
        await objectMessageSender.PushMessageToPeerAsync(
            new Peer(PeerType.User, input.UserId),
            updates,
            excludeAuthKeyId: input.PermAuthKeyId);
        await objectMessageSender.PushMessageToPeerAsync(
            new Peer(PeerType.Channel, channelId),
            updates,
            excludeUserId: input.UserId);

        return updates;
    }

    private async Task<IForumTopics> BuildForumTopicsResponseAsync(
        IRequestInput input,
        IChannelReadModel channelReadModel,
        List<TopicActivity> page,
        int totalCount)
    {
        var channelId = channelReadModel.ChannelId;
        var peer = new Peer(PeerType.Channel, channelId);
        var topicIds = page.Select(t => t.TopicId).Distinct().ToList();

        var mentionCounts = await mentionReadStateService.GetTopicMentionCountsAsync(input.UserId, peer)
            ?? new Dictionary<int, int>();
        var topicDrafts = await ForumTopicHelper.GetTopicDraftsAsync(
            queryProcessor,
            draftConverterService,
            input.UserId,
            channelId,
            input.Layer);

        var readStates = await threadReadStateService.GetManyAsync(
            input.UserId,
            topicIds.Select(id => (channelId, id)).ToList())
            ?? new Dictionary<string, ThreadReadStateDocument>();

        var topMessageIdList = page.Select(t => t.LastId).Where(id => id > 0).Distinct().ToList();
        IReadOnlyCollection<IMessageReadModel> topMessageReadModels = topMessageIdList.Count > 0
            ? (await queryProcessor.ProcessAsync(new GetMessagesByOwnerAndMessageIdListQuery(channelId, topMessageIdList)) ?? [])
            : [];

        // Compute per-topic unread counters.
        var pollDialog = await queryProcessor.ProcessAsync(new GetDialogByIdQuery(DialogId.Create(input.UserId, peer).Value));
        var unreadPollsByTopic = pollDialog?.UnreadPolls?.ToLookup(p => p.TopMsgId);
        var topics = new TVector<IForumTopic>();
        var userIds = new HashSet<long>();
        var channelIds = new HashSet<long> { channelId };

        foreach (var topic in page)
        {
            var doc = topic.Document;
            var topicId = topic.TopicId;
            var creatorId = ForumTopicHelper.GetCreatorId(doc);
            if (creatorId > 0)
            {
                userIds.Add(creatorId);
            }

            readStates.TryGetValue(IThreadReadStateService.Key(channelId, topicId), out var readState);
            var readInboxMaxId = readState?.ReadInboxMaxId ?? 0;
            var readOutboxMaxId = readState?.ReadOutboxMaxId ?? 0;
            var unreadCount = await threadReadStateService.GetUnreadCountAsync(channelId, topicId, readInboxMaxId,
                input.UserId, channelReadModel.Forum && topicId == ForumTopicHelper.GeneralTopicId);
            var unreadReactionsCount = await CountUnreadReactionsInTopicAsync(input.UserId, peer, topicId);
            var unreadPollVotesCount = unreadPollsByTopic != null
                ? unreadPollsByTopic[topicId].Count()
                : await CountUnreadPollVotesInTopicAsync(input.UserId, peer, topicId);

            mentionCounts.TryGetValue(topicId, out var unreadMentionsCount);
            topicDrafts.TryGetValue(topicId, out var draft);

            var counters = new ForumTopicCounters(
                TopMessageId: topic.LastId,
                ReadInboxMaxId: readInboxMaxId,
                ReadOutboxMaxId: readOutboxMaxId,
                UnreadCount: unreadCount,
                UnreadMentionsCount: unreadMentionsCount,
                UnreadReactionsCount: unreadReactionsCount,
                UnreadPollVotesCount: unreadPollVotesCount);

            topics.Add(ForumTopicHelper.ToForumTopic(doc, channelId, input.UserId, counters, draft));
        }

        // Convert top messages and collect all referenced users/chats.
        var messagesList = topMessageReadModels.Count > 0
            ? messageConverterService.ToMessageList(input.UserId, topMessageReadModels, [], [], [])
            : [];

        if (topMessageReadModels.Count > 0)
        {
            var (extraUserIds, extraChannelIds) = messageAppService.GetExtraPeerIds(topMessageReadModels);
            if (extraUserIds != null)
            {
                foreach (var uid in extraUserIds)
                {
                    if (uid > 0) userIds.Add(uid);
                }
            }

            if (extraChannelIds != null)
            {
                foreach (var cid in extraChannelIds)
                {
                    if (cid > 0) channelIds.Add(cid);
                }
            }
        }

        var channelIdList = channelIds.ToList();
        var channelMembers = await queryProcessor.ProcessAsync(
            new GetChannelMemberListByChannelIdListQuery(input.UserId, channelIdList)) ?? [];
        var chats = await chatConverterService.GetChannelListAsync(input, channelIdList, channelMembers) ?? [];
        var users = userIds.Count > 0
            ? (await userConverterService.GetUserListAsync(input, userIds.ToList(), false, false) ?? [])
            : [];

        var pts = await GetChannelPtsAsync(channelReadModel);

        return new TForumTopics
        {
            Count = totalCount,
            OrderByCreateDate = false,
            Topics = topics,
            Messages = new TVector<IMessage>(messagesList),
            Chats = new TVector<IChat>(chats),
            Users = new TVector<IUser>(users.Cast<IUser>()),
            Pts = pts
        };
    }

    private sealed record TopicActivity(BsonDocument Document, int TopicId, int LastId, int LastDate)
    {
        public bool Pinned => ForumTopicHelper.GetBoolean(Document, "Pinned", false);
        public int PinOrder => Pinned ? ForumTopicHelper.GetInt32(Document, "PinOrder", 0) : 0;
    }

    private async Task<List<TopicActivity>> ResolveTopicActivityAsync(long channelId, List<BsonDocument> documents)
    {
        if (documents.Count == 0) return [];

        var topicIds = documents.Select(ForumTopicHelper.GetTopicId).ToHashSet();
        var filter = Builders<BsonDocument>.Filter;
        var roots = filter.In("TopMsgId", topicIds);
        if (topicIds.Contains(ForumTopicHelper.GeneralTopicId))
            roots |= ForumTopicHelper.GeneralMessages();

        var latest = await mongoDatabase.GetCollection<BsonDocument>("eventflow-messagereadmodel")
            .Aggregate()
            .Match(filter.Eq("OwnerPeerId", channelId) & roots)
            .Sort(Builders<BsonDocument>.Sort.Ascending("TopMsgId").Ascending("MessageId"))
            .Group(new BsonDocument
            {
                { "_id", "$TopMsgId" },
                { "MessageId", new BsonDocument("$last", "$MessageId") },
                { "Date", new BsonDocument("$last", "$Date") }
            })
            .ToListAsync();

        var byTopic = latest.GroupBy(row =>
        {
            var root = ForumTopicHelper.GetInt32(row, "_id", ForumTopicHelper.GeneralTopicId);
            return topicIds.Contains(root) ? root : ForumTopicHelper.GeneralTopicId;
        }).ToDictionary(group => group.Key, group => group.MaxBy(row => row["MessageId"].ToInt32())!);
        return documents.Select(doc =>
        {
            var topicId = ForumTopicHelper.GetTopicId(doc);
            var date = ForumTopicHelper.GetInt32(doc, "Date", 0);
            return byTopic.TryGetValue(topicId, out var last)
                ? new TopicActivity(doc, topicId, last["MessageId"].ToInt32(), ForumTopicHelper.GetInt32(last, "Date", date))
                : new TopicActivity(doc, topicId, ForumTopicHelper.GetTopMessageId(doc), date);
        }).ToList();
    }

    private async Task<int> CountUnreadReactionsInTopicAsync(long userId, Peer peer, int topicId)
    {
        var readState = await queryProcessor.ProcessAsync(
            new GetUserConfigByKeyQuery(userId, ReactionReadState.GetKey(peer, topicId, null)));
        var readDate = ReactionReadState.ParseReadDate(readState?.Value);
        var unread = await queryProcessor.ProcessAsync(
            new GetMessagesWithUnreadReactionsQuery(
                peer.PeerId,
                userId,
                peer,
                0,
                0,
                100,
                0,
                0,
                readDate,
                topicId,
                null));
        return unread.Count;
    }

    private async Task<int> CountUnreadPollVotesInTopicAsync(long userId, Peer peer, int topicId)
    {
        var readState = await queryProcessor.ProcessAsync(
            new GetUserConfigByKeyQuery(userId, PollVoteReadState.GetKey(peer, topicId)));
        var global = await queryProcessor.ProcessAsync(new GetUserConfigByKeyQuery(userId, PollVoteReadState.GetKey(peer)));
        var readDate = Math.Max(PollVoteReadState.ParseReadDate(readState?.Value), PollVoteReadState.ParseReadDate(global?.Value));

        var pollMessages = await queryProcessor.ProcessAsync(
            new GetPollMessagesQuery(
                peer.PeerId,
                userId,
                0,
                0,
                100,
                0,
                0,
                topicId));

        var pollIds = pollMessages
            .Where(p => p.PollId.HasValue)
            .Select(p => p.PollId!.Value)
            .Distinct()
            .ToList();
        if (pollIds.Count == 0)
        {
            return 0;
        }

        var polls = await queryProcessor.ProcessAsync(new GetPollsQuery(pollIds));
        var publicPollIds = polls.Where(p => p.PublicVoters).Select(p => p.PollId).ToHashSet();
        if (publicPollIds.Count == 0)
        {
            return 0;
        }

        var recentVotes = await queryProcessor.ProcessAsync(
            new GetPollVotesByPollIdsQuery([.. publicPollIds], readDate));

        return recentVotes
            .Where(v => v.VoterPeerId != userId)
            .Select(v => v.PollId)
            .Distinct()
            .Count();
    }

    private async Task<int> GetChannelPtsAsync(IChannelReadModel? channelReadModel)
    {
        if (channelReadModel == null)
        {
            return 0;
        }

        var ptsReadModel = await queryProcessor.ProcessAsync(new GetPtsByPeerIdQuery(channelReadModel.ChannelId));
        var cachedPts = ptsHelper.GetCachedPts(channelReadModel.ChannelId);
        return Math.Max(Math.Max(channelReadModel.Pts, ptsReadModel?.Pts ?? 0), cachedPts);
    }
}
