using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Helpers;

internal readonly record struct ForumTopicCounters(
    int TopMessageId,
    int ReadInboxMaxId,
    int ReadOutboxMaxId,
    int UnreadCount,
    int UnreadMentionsCount,
    int UnreadReactionsCount,
    int UnreadPollVotesCount);

internal static class ForumTopicHelper
{
    public const int GeneralTopicId = 1;
    public const int DefaultIconColor = 0x6FB9F0;

    public static async Task EnsureGeneralTopicAsync(IMongoDatabase mongoDatabase, long channelId, long creatorId)
    {
        var topicsCol = mongoDatabase.GetCollection<BsonDocument>("forum_topics");
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("ChannelId", channelId),
            Builders<BsonDocument>.Filter.Eq("TopicId", GeneralTopicId)
        );

        var update = Builders<BsonDocument>.Update
            .SetOnInsert("_id", $"topic-{channelId}-{GeneralTopicId}")
            .SetOnInsert("ChannelId", channelId)
            .SetOnInsert("TopicId", GeneralTopicId)
            .SetOnInsert("Title", "General")
            .SetOnInsert("IconColor", DefaultIconColor)
            .SetOnInsert("IconEmojiId", 0L)
            .SetOnInsert("CreatorId", creatorId)
            .SetOnInsert("Date", DateTime.UtcNow.ToTimestamp())
            .SetOnInsert("Closed", false)
            .SetOnInsert("Hidden", false)
            .SetOnInsert("Pinned", false)
            .SetOnInsert("Short", false)
            .SetOnInsert("TitleMissing", false)
            .SetOnInsert("TopMessageId", GeneralTopicId);

        await topicsCol.UpdateOneAsync(filter, update, new UpdateOptions { IsUpsert = true });
    }

    public static async Task<BsonDocument?> GetTopicAsync(IMongoDatabase mongoDatabase, long channelId, int topicId)
    {
        var topicsCol = mongoDatabase.GetCollection<BsonDocument>("forum_topics");
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("ChannelId", channelId),
            Builders<BsonDocument>.Filter.Eq("TopicId", topicId)
        );

        return await topicsCol.Find(filter).FirstOrDefaultAsync();
    }

    public static int GetTopicId(BsonDocument doc) => GetInt32(doc, "TopicId", GeneralTopicId);

    public static int GetTopMessageId(BsonDocument doc) => GetInt32(doc, "TopMessageId", GetTopicId(doc));

    public static long GetCreatorId(BsonDocument doc) => GetInt64(doc, "CreatorId", 0);

    public static void CheckTopicForSend(IChannelReadModel channel, BsonDocument topic, long userId)
    {
        if (!GetBoolean(topic, "Closed", false) || channel.CreatorId == userId || GetCreatorId(topic) == userId)
            return;

        if (!channel.AdminList.Any(admin => admin.UserId == userId && admin.AdminRights.ManageTopics))
            RpcErrors.RpcErrors406.TopicClosed.ThrowRpcError();
    }

    public static TForumTopic ToForumTopic(
        BsonDocument doc,
        long channelId,
        long currentUserId = 0,
        int unreadMentionsCount = 0,
        IDraftMessage? draft = null)
    {
        var counters = new ForumTopicCounters(
            TopMessageId: GetTopMessageId(doc),
            ReadInboxMaxId: 0,
            ReadOutboxMaxId: 0,
            UnreadCount: 0,
            UnreadMentionsCount: unreadMentionsCount,
            UnreadReactionsCount: 0,
            UnreadPollVotesCount: 0);
        return ToForumTopic(doc, channelId, currentUserId, counters, draft);
    }

    /// <summary>
    /// Converts a <c>forum_topics</c> document plus real per-user read counters and draft into a
    /// <see cref="TForumTopic"/>.
    /// </summary>
    public static TForumTopic ToForumTopic(
        BsonDocument doc,
        long channelId,
        long currentUserId,
        ForumTopicCounters counters,
        IDraftMessage? draft = null)
    {
        var topicId = GetInt32(doc, "TopicId", GeneralTopicId);
        var creatorId = GetInt64(doc, "CreatorId", 0);
        var iconEmojiId = GetInt64(doc, "IconEmojiId", 0);

        return new TForumTopic
        {
            My = currentUserId != 0 && creatorId == currentUserId,
            Id = topicId,
            Date = GetInt32(doc, "Date", 0),
            Peer = new TPeerChannel { ChannelId = channelId },
            Title = GetString(doc, "Title", topicId == GeneralTopicId ? "General" : string.Empty),
            IconColor = GetInt32(doc, "IconColor", DefaultIconColor),
            IconEmojiId = iconEmojiId == 0 ? null : iconEmojiId,
            TopMessage = counters.TopMessageId > 0 ? counters.TopMessageId : GetTopMessageId(doc),
            ReadInboxMaxId = counters.ReadInboxMaxId,
            ReadOutboxMaxId = counters.ReadOutboxMaxId,
            UnreadCount = counters.UnreadCount,
            UnreadMentionsCount = counters.UnreadMentionsCount,
            UnreadReactionsCount = counters.UnreadReactionsCount,
            UnreadPollVotesCount = counters.UnreadPollVotesCount,
            FromId = new TPeerUser { UserId = creatorId },
            NotifySettings = new TPeerNotifySettings(),
            Closed = GetBoolean(doc, "Closed", false),
            Hidden = GetBoolean(doc, "Hidden", false),
            Pinned = GetBoolean(doc, "Pinned", false),
            Short = GetBoolean(doc, "Short", false),
            TitleMissing = GetBoolean(doc, "TitleMissing", false),
            Draft = draft
        };
    }

    /// <summary>
    /// The drafts a user holds in the topics of one forum, by topic id. The chat level draft is left
    /// out: it belongs to <c>dialog.draft</c>.
    /// </summary>
    public static async Task<Dictionary<int, IDraftMessage>> GetTopicDraftsAsync(
        IQueryProcessor queryProcessor,
        IDraftConverterService draftConverterService,
        long selfUserId,
        long channelId,
        int layer)
    {
        var drafts = await queryProcessor.ProcessAsync(
            new GetDraftListByPeerQuery(selfUserId, PeerType.Channel, channelId));

        var result = new Dictionary<int, IDraftMessage>();
        if (drafts == null)
        {
            return result;
        }

        foreach (var draft in drafts)
        {
            if (draft.Draft?.TopMsgId is not > 0)
            {
                continue;
            }

            result[draft.Draft.TopMsgId.Value] = draftConverterService.ToDraftMessage(draft);
        }

        return result;
    }

    public static FilterDefinition<BsonDocument> GeneralMessages()
    {
        var filter = Builders<BsonDocument>.Filter;
        return filter.Eq("TopMsgId", BsonNull.Value) | filter.Eq("TopMsgId", GeneralTopicId) |
               (filter.Eq("ForumTopic", false) & filter.Gt("ReplyToMsgId", 0));
    }

    public static async Task<int?> ResolveTopicForSendAsync(IMongoDatabase database, IQueryProcessor queries,
        IChannelReadModel? channel, IInputReplyTo? inputReplyTo, long userId)
    {
        if (inputReplyTo is not TInputReplyToMessage reply || reply.MonoforumPeerId != null)
            return null;
        if (channel is not { Forum: true, IsMonoforum: false })
            return reply.TopMsgId;

        var explicitTopic = reply.TopMsgId is > GeneralTopicId;
        if (!explicitTopic && (reply.ReplyToPeerId != null || reply.ReplyToMsgId <= GeneralTopicId))
            return reply.TopMsgId = null;

        var topicId = explicitTopic ? reply.TopMsgId!.Value : reply.ReplyToMsgId;
        var topic = await GetTopicAsync(database, channel.ChannelId, topicId);
        if (topic == null && !explicitTopic)
        {
            var parent = await queries.ProcessAsync(
                new GetMessageByIdQuery(MessageId.Create(channel.ChannelId, reply.ReplyToMsgId).Value));
            if (parent != null)
            {
                if (!parent.ForumTopic || parent.TopMsgId is not > GeneralTopicId)
                    return reply.TopMsgId = null;

                topicId = parent.TopMsgId.Value;
                topic = await GetTopicAsync(database, channel.ChannelId, topicId);
            }
        }

        if (topic == null)
            RpcErrors.RpcErrors406.TopicDeleted.ThrowRpcError();
        CheckTopicForSend(channel, topic!, userId);

        return reply.TopMsgId = topicId;
    }

    public static int GetInt32(BsonDocument doc, string name, int defaultValue)
    {
        if (!doc.TryGetValue(name, out var value) || value.IsBsonNull)
        {
            return defaultValue;
        }

        return value.BsonType switch
        {
            BsonType.Int32 => value.AsInt32,
            BsonType.Int64 => (int)value.AsInt64,
            BsonType.Double => (int)value.AsDouble,
            _ => defaultValue
        };
    }

    public static long GetInt64(BsonDocument doc, string name, long defaultValue)
    {
        if (!doc.TryGetValue(name, out var value) || value.IsBsonNull)
        {
            return defaultValue;
        }

        return value.BsonType switch
        {
            BsonType.Int64 => value.AsInt64,
            BsonType.Int32 => value.AsInt32,
            BsonType.Double => (long)value.AsDouble,
            _ => defaultValue
        };
    }

    public static string GetString(BsonDocument doc, string name, string defaultValue)
    {
        return doc.TryGetValue(name, out var value) && value.BsonType == BsonType.String ? value.AsString : defaultValue;
    }

    public static bool GetBoolean(BsonDocument doc, string name, bool defaultValue)
    {
        return doc.TryGetValue(name, out var value) && value.BsonType == BsonType.Boolean ? value.AsBoolean : defaultValue;
    }
}
