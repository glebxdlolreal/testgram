using MongoDB.Bson;
using Microsoft.Extensions.Configuration;

namespace MyTelegram.ReadModel.MongoDB;

public class MongoDbIndexesCreator(
    IMongoDatabase database,
    IReadModelDescriptionProvider descriptionProvider,
    IMongoDbEventPersistenceInitializer eventPersistenceInitializer,
    IConfiguration? configuration = null)
    : MongoDbIndexesCreatorBase(database,
        descriptionProvider,
        eventPersistenceInitializer), ITransientDependency
{
    protected override async Task CreateAllIndexesCoreAsync()
    {
        await CreateIndexAsync<DialogReadModel>(p => p.OwnerId);
        await CreateIndexAsync<DialogReadModel>(p => p.Pinned);
        // bots.getBotRecommendations resolves a bot's user base by scanning dialogs pointing at it.
        await CreateIndexAsync<DialogReadModel>(p => p.ToPeerId);
        await CreateCompoundIndexAsync(
            Builders<DialogReadModel>.IndexKeys
                .Ascending(p => p.OwnerId)
                .Descending(p => p.TopMessage));

        // The same method's two shapes: the bot's audience (ToPeerId + ToPeerType + IsDeleted, sorted by
        // OwnerId) and the overlap aggregation ($in on OwnerId + ToPeerType + IsDeleted, grouped by
        // ToPeerId). Without these, every private dialog of a popular bot is fetched to re-check flags.
        // IsDeleted is matched with $ne (a range, not an equality), so it must come *after* the sort
        // field: measured on this mongod, putting it before OwnerId still forced an in-memory SORT stage,
        // while this order serves the sort from the index.
        await CreateCompoundIndexAsync<DialogReadModel>("idx_dialog_topeer_type_owner_deleted",
            p => p.ToPeerId, p => p.ToPeerType, p => p.OwnerId, p => p.IsDeleted);
        await CreateCompoundIndexAsync<DialogReadModel>("idx_dialog_owner_type_deleted_topeer",
            p => p.OwnerId, p => p.ToPeerType, p => p.IsDeleted, p => p.ToPeerId);

        await CreateIndexAsync<MessageReadModel>(p => p.MessageId);
        await CreateIndexAsync<MessageReadModel>(p => p.OwnerPeerId);
        await CreateIndexAsync<MessageReadModel>(p => p.MessageType);
        await CreateIndexAsync<MessageReadModel>(p => p.Pinned);
        await CreateIndexAsync<MessageReadModel>(p => p.Pts);
        await CreateIndexAsync<MessageReadModel>(p => p.ToPeerType);
        await CreateIndexAsync<MessageReadModel>(p => p.SendMessageType);
        // Resolves a poll back to the message carrying it.
        await CreateIndexAsync<MessageReadModel>(p => p.PollId);
        await CreateCompoundIndexAsync(
            Builders<MessageReadModel>.IndexKeys
                .Ascending(p => p.OwnerPeerId)
                .Ascending(p => p.ToPeerId)
                .Descending(p => p.MessageId));
        await CreateCompoundIndexAsync(
            Builders<MessageReadModel>.IndexKeys
                .Ascending(p => p.OwnerPeerId)
                .Ascending(p => p.Pts));
        await CreateCompoundIndexAsync(
            Builders<MessageReadModel>.IndexKeys
                .Ascending(p => p.OwnerPeerId)
                .Descending(p => p.MessageId));
        // Feed scans restrict to broadcast posts and compare the full (Date, OwnerPeerId, MessageId)
        // cursor. Keep the owner/date/message prefix together so readFeed counts do not scan every
        // message in a channel set.
        await CreateRawIndexAsync("eventflow-messagereadmodel", "idx_feed_owner_post_date_peer_msg",
            ["OwnerPeerId", "Post", "Date", "MessageId"]);

        // A message thread is read through either leg of "ReplyToMsgId == root || TopMsgId == root"
        // (see GetMessagesQueryHandler), and both legs are scoped to the chat the thread lives in.
        // See https://corefork.telegram.org/api/threads
        await CreateCompoundIndexAsync<MessageReadModel>("idx_message_owner_replyto_msgid",
            p => p.OwnerPeerId, p => p.ReplyToMsgId, p => p.MessageId);
        await CreateCompoundIndexAsync<MessageReadModel>("idx_message_owner_topmsg_msgid",
            p => p.OwnerPeerId, p => p.TopMsgId, p => p.MessageId);

        // contacts.getTopPeers aggregates one user's recent outgoing messages, and this is the largest
        // collection in the system: without Out and Date in the index, the single-field OwnerPeerId one
        // above makes it fetch every message that user ever sent just to re-check the two.
        // See https://corefork.telegram.org/api/top-rating
        await CreateCompoundIndexAsync<MessageReadModel>("idx_message_owner_out_date",
            p => p.OwnerPeerId, p => p.Out, p => p.Date);

        await CreateIndexAsync<UserReadModel>(p => p.UserId);
        await CreateIndexAsync<UserReadModel>(p => p.PhoneNumber);
        await CreateIndexAsync<UserReadModel>(p => p.FirstName);
        await CreateIndexAsync<ChannelReadModel>(p => p.ChannelId);
        await CreateIndexAsync<ChannelFullReadModel>(p => p.ChannelId);
        await CreateIndexAsync<ChannelMemberReadModel>(p => p.ChannelId);
        await CreateIndexAsync<ChannelMemberReadModel>(p => p.UserId);
        await CreateCompoundIndexAsync<ChannelMemberReadModel>(p => p.ChannelId, p => p.UserId);
        await CreateIndexAsync<ChannelMemberReadModel>(p => p.Kicked);
        await CreateIndexAsync<ChannelMemberReadModel>(p => p.IsBot);

        // channels.getChannelRecommendations runs two shapes over this collection on every call: the
        // audience sample (ChannelId + Left/Kicked/IsBot, sorted by UserId) and the overlap aggregation
        // ($in on UserId + Left/Kicked, grouped by ChannelId). The single-field indexes above make each
        // one fetch every membership row of the channel just to re-check the boolean flags; these two
        // cover the filters outright. The flags are matched with $ne (a range), so the sort/group field
        // has to precede them - with the flags first, mongod still added an in-memory SORT stage.
        await CreateCompoundIndexAsync<ChannelMemberReadModel>("idx_channelmember_channel_user_flags",
            p => p.ChannelId, p => p.UserId, p => p.Left, p => p.Kicked, p => p.IsBot);
        await CreateCompoundIndexAsync<ChannelMemberReadModel>("idx_channelmember_user_flags_channel",
            p => p.UserId, p => p.Left, p => p.Kicked, p => p.ChannelId);
        //await CreateIndexAsync<AuthKeyReadModel>(p => p.TempAuthKeyId);

        await CreateIndexAsync<DeviceReadModel>(p => p.PermAuthKeyId);
        await CreateIndexAsync<DeviceReadModel>(p => p.TempAuthKeyId);
        await CreateIndexAsync<DeviceReadModel>(p => p.UserId);
        await CreateIndexAsync<DeviceReadModel>(p => p.IsActive);

        // Stats ingestion counts muted subscribers per channel (notify_on/muted gauges).
        await CreateIndexAsync<PeerNotifySettingsReadModel>(p => p.PeerId);

        await CreateIndexAsync<ContactReadModel>(p => p.SelfUserId);
        await CreateIndexAsync<ContactReadModel>(p => p.TargetUserId);
        await CreateCompoundIndexAsync<ContactReadModel>(p => p.SelfUserId, p => p.TargetUserId);
        await CreateIndexAsync<ImportedContactReadModel>(p => p.SelfUserId);
        await CreateIndexAsync<ImportedContactReadModel>(p => p.Phone);
        //await CreateIndexAsync<FileReadModel>(p => p.UserId);
        //await CreateIndexAsync<FileReadModel>(p => p.FileId);
        //await CreateIndexAsync<FileReadModel>(p => p.ServerFileId);
        //await CreateIndexAsync<FileReadModel>(p => p.FileReference);

        await CreateIndexAsync<UserNameReadModel>(p => p.UserName);
        await CreateIndexAsync<UserNameReadModel>(p => p.PeerId);

        //await CreateIndexAsync<PushUpdatesReadModel>(p => p.PeerId);
        //await CreateIndexAsync<PushUpdatesReadModel>(p => p.Pts);
        //await CreateIndexAsync<PushUpdatesReadModel>(p => p.SeqNo);

        await CreateIndexAsync<ReadingHistoryReadModel>(p => p.MessageId);
        await CreateIndexAsync<ReadingHistoryReadModel>(p => p.TargetPeerId);
        await CreateCompoundIndexAsync<ReadingHistoryReadModel>(p => p.TargetPeerId, p => p.MessageId);

        await CreateIndexAsync<PtsReadModel>(p => p.PeerId);
        await CreateIndexAsync<EncryptedChatReadModel>(p => p.ChatId);
        await CreateIndexAsync<EncryptedChatReadModel>(p => p.AdminId);
        await CreateIndexAsync<EncryptedChatReadModel>(p => p.ParticipantId);

        // updates.getDifference reads this collection on every call, three times over (the pts box, the
        // channel stream and the secret-chat handshake replay), and it is append-only and never pruned.
        // These were previously declared only in QueryServerMongoDbIndexesCreator, which nothing ever
        // invokes - CreateAllIndexesAsync is called from the data seeder alone, and the seeder resolves
        // THIS creator - so the collection ran unindexed.
        var watches = database.GetCollection<BsonDocument>("channel_difference_watches");
        await watches.Indexes.CreateManyAsync([
            new CreateIndexModel<BsonDocument>(new BsonDocument("Expires", 1), new CreateIndexOptions { ExpireAfter = TimeSpan.Zero }),
            new CreateIndexModel<BsonDocument>(new BsonDocument { { "ChannelId", 1 }, { "Expires", 1 } })
        ]);
        await CreateCompoundIndexAsync<PushDeviceReadModel>("idx_push_owner_key", p => p.UserId, p => p.PermAuthKeyId);
        await CreateCompoundIndexAsync<UpdatesReadModel>("idx_updates_owner_type_qts",
            p => p.OwnerPeerId, p => p.UpdatesType, p => p.MessageId);
        await CreateIndexAsync<UpdatesReadModel>(p => p.OwnerPeerId);
        await CreateIndexAsync<UpdatesReadModel>(p => p.ChannelId);
        await CreateIndexAsync<UpdatesReadModel>(p => p.Pts);
        await CreateIndexAsync<UpdatesReadModel>(p => p.GlobalSeqNo);

        // The handshake replay (GetUpdatesByGlobalSeqNoQuery) filters OwnerPeerId + UpdatesType and then
        // ranges and sorts on GlobalSeqNo. The single-field indexes above cannot serve that shape: measured
        // against a 84k-row collection, OwnerPeerId_1 alone still fetched 13k documents and blocked on an
        // in-memory sort (61ms), while this compound index answers it from the index (0 documents, 1ms).
        // Field order matters - the two equality fields must precede the range/sort field.
        await CreateCompoundIndexAsync<UpdatesReadModel>("idx_updates_owner_type_seq",
            p => p.OwnerPeerId, p => p.UpdatesType, p => p.GlobalSeqNo);
        // Compound indexes backing ordered GetUpdatesQuery (OwnerPeerId + Pts ASC) and
        // GetChannelUpdatesByGlobalSeqNoQuery (OwnerPeerId + GlobalSeqNo ASC).
        await CreateCompoundIndexAsync<UpdatesReadModel>("idx_updates_owner_pts",
            p => p.OwnerPeerId, p => p.Pts);
        await CreateCompoundIndexAsync<UpdatesReadModel>("idx_updates_owner_seq",
            p => p.OwnerPeerId, p => p.GlobalSeqNo);

        await CreateIndexAsync<PtsForAuthKeyIdReadModel>(p => p.PeerId);
        await CreateIndexAsync<PtsForAuthKeyIdReadModel>(p => p.PermAuthKeyId);
        await CreateIndexAsync<PtsForAuthKeyIdReadModel>(p => p.GlobalSeqNo);
        await CreateIndexAsync<PtsForAuthKeyIdReadModel>(p => p.Pts);
        await CreateCompoundIndexAsync<PtsForAuthKeyIdReadModel>("idx_pts_authkey_peer_perm",
            p => p.PeerId, p => p.PermAuthKeyId);

        await CreateIndexAsync<RpcResultReadModel>(p => p.ReqMsgId);
        await CreateIndexAsync<RpcResultReadModel>(p => p.UserId);

        await CreateIndexAsync<ReplyReadModel>(p => p.ChannelId);
        await CreateIndexAsync<ReplyReadModel>(p => p.MessageId);
        await CreateCompoundIndexAsync<ReplyReadModel>(p => p.ChannelId, p => p.MessageId);

        await CreateIndexAsync<DialogFilterReadModel>(p => p.OwnerUserId);
        await CreateIndexAsync<DialogFilterSettingsReadModel>(p => p.OwnerUserId);
        await CreateRawIndexAsync("user_channel_news", "idx_user_channel_news_user_in_news",
            ["user_id", "in_news"]);
        await CreateRawIndexAsync("user_channel_news", "idx_user_channel_news_user_enabled",
            ["user_id", "in_news", "channel_id"]);
        await CreateRawIndexAsync("feed_events", "idx_feed_events_user_peer_date",
            ["user_id", "peer_id", "date"]);
        await CreateRawIndexAsync("feed_events", "idx_feed_events_window", ["user_id", "date"]);
        await CreateRawIndexAsync("feed_hidden_channels", "idx_feed_hidden_cursor", ["user_id", "hidden_at", "channel_id"]);
        await CreateRawIndexAsync("feed_recommendations", "idx_feed_recommendations_recent",
            ["user_id", "scope", "created_at"]);
        await database.GetCollection<BsonDocument>("feed_recommendations").Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(new BsonDocument("expires_at", 1),
                new CreateIndexOptions { Name = "ttl_feed_recommendations", ExpireAfter = TimeSpan.Zero }));
        var servedCollection = database.GetCollection<BsonDocument>("feed_for_you_served");
        var servedTtlIndex = new CreateIndexModel<BsonDocument>(new BsonDocument("updated_at", 1),
            new CreateIndexOptions { Name = "ttl_feed_for_you_served", ExpireAfter = TimeSpan.FromDays(30) });
        try
        {
            await servedCollection.Indexes.CreateOneAsync(servedTtlIndex);
        }
        catch (MongoCommandException ex) when (ex.Code is 85 or 86)
        {
            await servedCollection.Indexes.DropOneAsync("ttl_feed_for_you_served");
            await servedCollection.Indexes.CreateOneAsync(servedTtlIndex);
        }
        await database.GetCollection<BsonDocument>("widget_data_change_windows").Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(new BsonDocument("expires_at", 1),
                new CreateIndexOptions { Name = "ttl_widget_data_change_windows", ExpireAfter = TimeSpan.Zero }));
        await CreateRawIndexAsync("feed_read_positions", "idx_feed_read_positions_user_filter",
            ["user_id", "filter_id"]);
        await CreateRawIndexAsync("feed_sponsored", "idx_feed_sponsored_active_window",
            ["enabled", "for_you", "start_date", "end_date"]);
        await CreateRawIndexAsync("feed_sponsored_impressions", "idx_feed_sponsored_impressions_random_user",
            ["random_id", "user_id", "issued_at"]);
        await CreateRawIndexAsync("feed_sponsored_impressions", "idx_feed_sponsored_impressions_user_time",
            ["user_id", "issued_at"]);
        var ttlDays = int.TryParse(configuration?["Feed:SponsoredImpressionTtlDays"], out var configuredTtlDays)
            ? Math.Clamp(configuredTtlDays, 1, 3650)
            : 30;
        const string ttlIndexName = "idx_feed_sponsored_impressions_ttl";
        var impressionsCollection = database.GetCollection<BsonDocument>("feed_sponsored_impressions");
        var ttlIndex = new CreateIndexModel<BsonDocument>(new BsonDocument("issued_at", 1),
            new CreateIndexOptions { Name = ttlIndexName, ExpireAfter = TimeSpan.FromDays(ttlDays) });
        try
        {
            await impressionsCollection.Indexes.CreateOneAsync(ttlIndex);
        }
        catch (MongoCommandException ex) when (ex.Code is 85 or 86)
        {
            // TTL options may change between deployments while MongoDB retains the existing index.
            await impressionsCollection.Indexes.DropOneAsync(ttlIndexName);
            await impressionsCollection.Indexes.CreateOneAsync(ttlIndex);
        }
        await CreateRawIndexAsync("bot_profile_widgets", "idx_bot_profile_widgets_bot_user",
            ["bot_user_id"]);
        await CreateRawIndexAsync("bot_profile_widgets", "idx_bot_profile_widgets_bot_chat",
            ["bot_user_id", "user_id"]);
        await CreateIndexAsync<QuickReplyListReadModel>(p => p.OwnerUserId);
        await CreateIndexAsync<PollReadModel>(p => p.ToPeerId);
        await CreateIndexAsync<PollReadModel>(p => p.PollId);
        // Scanned by the poll auto-close background service.
        await CreateIndexAsync<PollReadModel>(p => p.CloseDate);
        await CreateIndexAsync<PollAnswerVoterReadModel>(p => p.PollId);
        await CreateCompoundIndexAsync<PollAnswerVoterReadModel>(p => p.PollId, p => p.VoterPeerId);
        await CreateIndexAsync<PollAnswerVoterReadModel>(p => p.Option);
        await CreateIndexAsync<PollAnswerVoterReadModel>(p => p.VoterPeerId);
        // Recent voters are read newest-first.
        await CreateIndexAsync<PollAnswerVoterReadModel>(p => p.Date);

        await CreateIndexAsync<LanguageReadModel>(p => p.LanguageCode);
        await CreateIndexAsync<LanguageTextReadModel>(p => p.LanguageCode);
        await CreateIndexAsync<LanguageTextReadModel>(p => p.Platform);
        await CreateCompoundIndexAsync<LanguageTextReadModel>(p => p.LanguageCode, p => p.Platform);

		await CreateIndexAsync<UserConfigReadModel>(p => p.UserId);
        await CreateIndexAsync<UserConfigReadModel>(p => p.Key);
        await CreateCompoundIndexAsync<UserConfigReadModel>(p => p.UserId, p => p.Key);

        await CreateIndexAsync<MessageTokenReadModel>(p => p.OwnerPeerId);
        await CreateIndexAsync<MessageTokenReadModel>(p => p.ToPeerId);
        await CreateIndexAsync<MessageTokenReadModel>(p => p.MessageId);
        await CreateCompoundIndexAsync(
            Builders<MessageTokenReadModel>.IndexKeys
                .Ascending(p => p.OwnerPeerId)
                .Ascending(p => p.ToPeerId)
                .Descending(p => p.MessageId));
        await CreateIndexAsync<MessageTokenReadModel>(p => p.Tokens);

        var snapShotCollectionName = "snapShots";
        await CreateIndexAsync<MongoDbSnapshotDataModel>(p => p.AggregateId, snapShotCollectionName);
        await CreateIndexAsync<MongoDbSnapshotDataModel>(p => p.AggregateName, snapShotCollectionName);
        await CreateIndexAsync<MongoDbSnapshotDataModel>(p => p.AggregateSequenceNumber, snapShotCollectionName);

        // The four messages.getEmoji*Groups methods each filter emoji_groups on For and sort by
        // Order, Title. The collection is seeded outside EventFlow, so it only had the default
        // _id_ index and every category lookup was a collection scan.
        await CreateRawIndexAsync("emoji_groups", "For", "Order", "Title");

        // FileReadModel is owned by the external file-server and looked up by FileId on every
        // upload.getFile chunk for client-uploaded encrypted media; without this index every chunk
        // forces a full collection scan.
        await CreateRawIndexAsync("eventflow-filereadmodel", "idx_filereadmodel_fileid", ["FileId"]);

        await CreateCallIndexesAsync();
        await CreateBusinessBotIndexesAsync();
        await CreateBotFatherIndexesAsync();
        await CreatePrivateChatNoForwardsIndexesAsync();
        await CreateTakeoutIndexesAsync();
    }

    /// <summary>
    /// Indexes for Takeout session state (<c>takeout_sessions</c>) and optional security delay
    /// tracking (<c>takeout_init_delays</c>). See https://corefork.telegram.org/api/takeout
    /// </summary>
    private async Task CreateTakeoutIndexesAsync()
    {
        await CreateRawIndexAsync("takeout_sessions", "idx_userid_active", ["UserId", "Active"]);
        await CreateRawIndexAsync("takeout_sessions", "idx_expires_at", ["ExpiresAt"]);
        await CreateRawIndexAsync("takeout_init_delays", "idx_userid_authkey", ["UserId", "PermAuthKeyId"], unique: true);
    }

    /// <summary>
    /// Indexes of the call session store. The one on Date is a TTL index: a call session is only
    /// interesting for as long as the client may still ask about it, and the collection would otherwise
    /// grow without bound. See https://corefork.telegram.org/api/end-to-end/voice-calls
    /// </summary>
    private async Task CreateCallIndexesAsync()
    {
        const string collection = "call_sessions";

        await CreateRawIndexAsync(collection, "idx_callid_accesshash", ["CallId", "AccessHash"], unique: true);
        await CreateRawIndexAsync(collection, "idx_callerid_date", ["CallerId", "-Date"]);
        await CreateRawIndexAsync(collection, "idx_calleeid_date", ["CalleeId", "-Date"]);
        await CreateRawIndexAsync(collection, "idx_state_date", ["State", "-Date"]);
        await CreateRawIndexAsync(collection, "idx_date", ["-Date"], expireAfterSeconds: 30 * 24 * 60 * 60);
    }

    /// <summary>
    /// Indexes of the connected-business-bot store. A bot may hold one connection per user, which the
    /// unique indexes enforce. See https://corefork.telegram.org/api/business#connected-bots
    /// </summary>
    private async Task CreateBusinessBotIndexesAsync()
    {
        const string connectedBots = "connected_business_bots";

        await CreateRawIndexAsync(connectedBots, "idx_userid", ["UserId"]);
        await CreateRawIndexAsync(connectedBots, "idx_botid", ["BotId"]);
        await CreateRawIndexAsync(connectedBots, "idx_connectionid", ["ConnectionId"], unique: true);
        await CreateRawIndexAsync(connectedBots, "idx_userid_botid", ["UserId", "BotId"], unique: true);

        await CreateRawIndexAsync("paused_business_bot_chats", "idx_userid_peerid", ["UserId", "PeerId"], unique: true);
        await CreateRawIndexAsync("paused_business_bot_chats", "idx_userid", ["UserId"]);

        // Business chat links are addressed by slug.
        await CreateRawIndexAsync("businesschatlinks", "idx_slug", ["Slug"], unique: true);
        await CreateRawIndexAsync("businesschatlinks", "idx_userid", ["UserId"]);
    }

    /// <summary>
    /// Indexes of the BotFather conversation state. One bot per username and per bot user id.
    /// </summary>
    private async Task CreateBotFatherIndexesAsync()
    {
        const string collection = "botfather-bot-state";

        await CreateRawIndexAsync(collection, "idx_ownerid", ["OwnerId"]);
        await CreateRawIndexAsync(collection, "idx_username", ["Username"], unique: true);
        await CreateRawIndexAsync(collection, "idx_botuserid", ["BotUserId"], unique: true);
    }

    private async Task CreatePrivateChatNoForwardsIndexesAsync()
    {
        const string collectionName = "private_chat_noforwards";
        var collection = database.GetCollection<BsonDocument>(collectionName);
        var canonicalKeys = Builders<BsonDocument>.IndexKeys.Combine(
            Builders<BsonDocument>.IndexKeys.Ascending("UserId1"),
            Builders<BsonDocument>.IndexKeys.Ascending("UserId2"));
        var canonicalOptions = new CreateIndexOptions<BsonDocument>
        {
            Name = "idx_private_chat_noforwards_pair",
            Unique = true,
            PartialFilterExpression = Builders<BsonDocument>.Filter.Gt("UserId1", 0L)
        };
        await collection.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(canonicalKeys, canonicalOptions));

        await CreateRawIndexAsync(collectionName, "idx_owner_peer_enabled",
            ["OwnerUserId", "PeerUserId", "Enabled"]);
    }
}
