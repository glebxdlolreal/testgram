using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Schema;
using MyTelegram.Schema.Premium;

namespace MyTelegram.Messenger.Services.Boosts;

/// <summary>
/// Central service for Telegram Boost slots, channel level synchronization, bot boost notifications,
/// and giveaway/gift boost lifecycle.
/// See https://corefork.telegram.org/api/boost
/// </summary>
public interface IBoostService
{
    /// <summary>
    /// Ensures a Premium account holds its baseline subscription slots and that no active slot carries
    /// legacy <c>Slot &lt;= 0</c> (which Android treats as "no free slot").
    /// </summary>
    Task EnsureSubscriptionSlotsAsync(long userId, CancellationToken cancellationToken = default);

    /// <summary>Extends <c>Expires</c> of the user's subscription-backed slots when Premium is renewed.</summary>
    Task ExtendSubscriptionSlotsAsync(long userId, long newExpiresAt, CancellationToken cancellationToken = default);

    /// <summary>Expires the user's subscription-backed slots when Premium lapses and updates affected channels/bots.</summary>
    Task RevokeSubscriptionSlotsAsync(long userId, CancellationToken cancellationToken = default);

    /// <summary>Returns the user's active (<c>Expires &gt; now</c>) personal boost slots ordered by slot id.</summary>
    Task<List<ParsedBoostDocument>> GetUserActiveSlotsAsync(long userId, int? nowOverride = null,
        CancellationToken cancellationToken = default);

    /// <summary>Counts how many active user boost slots <paramref name="userId"/> currently assigns to <paramref name="channelId"/>.</summary>
    Task<int> GetUserActiveBoostCountAsync(long channelId, long userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// True when <paramref name="channelReadModel"/> is a supergroup with <c>boosts_unrestrict &gt; 0</c>
    /// and <paramref name="userId"/> has applied at least that many active boosts to it.
    /// </summary>
    Task<bool> HasUnrestrictBoostsAsync(IChannelReadModel channelReadModel, long userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Recomputes the channel's boost level from active boosts, updates <see cref="IChannelBoostLevelCache"/>,
    /// and emits <see cref="UpdateBoostLevelCommand"/> when the level changed.
    /// </summary>
    Task<int> SyncChannelBoostLevelAsync(long channelId, CancellationToken cancellationToken = default);

    /// <summary>Notifies all bot administrators of <paramref name="channelId"/> via <c>updateBotChatBoost</c>.</summary>
    Task NotifyBotsBoostChangedAsync(long channelId, ParsedBoostDocument boost, bool removed = false,
        CancellationToken cancellationToken = default);

    /// <summary>Builds a <see cref="TMyBoosts"/> response containing active slots and referenced channels.</summary>
    Task<IMyBoosts> BuildMyBoostsResponseAsync(IRequestInput input, IReadOnlyList<ParsedBoostDocument> activeSlots,
        int? nowOverride = null, CancellationToken cancellationToken = default);

    /// <summary>Records unclaimed giveaway boosts immediately when a Premium giveaway starts.</summary>
    Task RecordGiveawayBoostsAsync(string giveawayKey, long channelId, int giveawayMsgId, int winnersCount,
        int multiplier, int expiresAt, long? stars = null, CancellationToken cancellationToken = default);

    /// <summary>Records the single channel boost entry carrying <c>yearly_boosts</c> when a Stars giveaway starts.</summary>
    Task RecordStarsGiveawayBoostAsync(string giveawayKey, long channelId, int giveawayMsgId, int yearlyBoosts,
        int expiresAt, long stars, CancellationToken cancellationToken = default);

    /// <summary>Records direct channel gift code boosts (<c>inputStorePaymentPremiumGiftCode</c> with <c>boost_peer</c>).</summary>
    Task RecordChannelGiftCodeBoostsAsync(long channelId, long creatorUserId,
        IReadOnlyList<(long RecipientUserId, string Slug)> recipients, int multiplier, int expiresAt,
        CancellationToken cancellationToken = default);

    /// <summary>Updates giveaway boosts once winners and gift codes are assigned.</summary>
    Task FinalizeGiveawayBoostsAsync(string giveawayKey, long channelId, int giveawayMsgId,
        IReadOnlyList<(long WinnerUserId, string? GiftSlug, bool Unclaimed)> results,
        int multiplier, int expiresAt, long? stars = null, long creatorUserId = 0,
        CancellationToken cancellationToken = default);

    /// <summary>Updates <c>GiveawayMsgId</c> on existing boost entries for a giveaway after message anchoring.</summary>
    Task UpdateGiveawayBoostMessageIdAsync(string giveawayKey, int giveawayMsgId, CancellationToken cancellationToken = default);

    /// <summary>Marks a giveaway/gift boost claimed when a user redeems its gift code via <c>payments.applyGiftCode</c>.</summary>
    Task MarkGiftCodeBoostClaimedAsync(string slug, long claimedByUserId, CancellationToken cancellationToken = default);

    /// <summary>Processes expired channel boosts whose level/bot notifications have not yet been dispatched.</summary>
    Task<int> ProcessExpiredChannelBoostsAsync(CancellationToken cancellationToken = default);
}

public sealed class BoostService(
    IMongoDatabase mongoDatabase,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IBoostLevelCalculator boostLevelCalculator,
    IChannelBoostLevelCache channelBoostLevelCache,
    IChatConverterService chatConverterService,
    IUserConverterService userConverterService,
    IBotUpdatesSender botUpdatesSender,
    IEventBus eventBus,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    ILogger<BoostService> logger) : IBoostService, ITransientDependency
{
    private IMongoCollection<BsonDocument> BoostsCollection =>
        mongoDatabase.GetCollection<BsonDocument>(BoostSlotHelper.CollectionName);

    public async Task EnsureSubscriptionSlotsAsync(long userId, CancellationToken cancellationToken = default)
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var userDocs = await BoostsCollection
            .Find(Builders<BsonDocument>.Filter.Eq("UserId", userId))
            .ToListAsync(cancellationToken);

        var parsed = userDocs.Select(BoostDocumentReader.Parse).ToList();
        var activeUserSlots = parsed.Where(p => p.IsUserSlot && p.IsActive(now)).ToList();

        // Normalize any legacy active slot carrying Slot <= 0 to a unique positive slot id (>= 1),
        // since Android treats slot == 0 as "no free slot available".
        var maxSlot = parsed.Count > 0 ? parsed.Max(p => p.Slot) : 0;
        foreach (var badSlot in activeUserSlots.Where(p => p.Slot <= 0))
        {
            var newSlot = Math.Max(1, ++maxSlot);
            await BoostsCollection.UpdateOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", badSlot.RawId),
                Builders<BsonDocument>.Update
                    .Set("Slot", newSlot)
                    .Set("IsSlot", true),
                cancellationToken: cancellationToken);
        }

        // If the account is Premium (including seeded/legacy Premium accounts created before
        // BoostSlotHelper existed) and has no active slots at all, grant the 4 default subscription slots.
        if (activeUserSlots.Count > 0)
        {
            return;
        }

        var user = await userAppService.GetAsync((long?)userId);
        if (user is not { Premium: true })
        {
            return;
        }

        var (expiresAt, grantBoostSlots) = await GetPremiumTermInfoAsync(userId, cancellationToken);
        if (!grantBoostSlots)
        {
            return;
        }

        if (expiresAt is null or <= 0 || expiresAt <= now)
        {
            var defaultDays = Math.Max(1, options.CurrentValue.Boosts.DefaultSlotLifetimeDays);
            expiresAt = now + (long)defaultDays * 86400;
        }

        await BoostSlotHelper.GrantAsync(
            mongoDatabase,
            userId,
            PremiumSubscriptionService.SubscriptionBoostSlots,
            expiresAt.Value,
            gift: false);
    }

    public async Task ExtendSubscriptionSlotsAsync(long userId, long newExpiresAt,
        CancellationToken cancellationToken = default)
    {
        var expires = (int)Math.Clamp(newExpiresAt, 0, int.MaxValue);
        var docs = await BoostsCollection
            .Find(Builders<BsonDocument>.Filter.Eq("UserId", userId))
            .ToListAsync(cancellationToken);

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var extendedAny = false;
        foreach (var doc in docs)
        {
            var parsed = BoostDocumentReader.Parse(doc);
            if (!parsed.IsUserSlot)
            {
                continue;
            }

            if (string.Equals(parsed.SlotOrigin, "gift", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (parsed.Expires < expires)
            {
                await BoostsCollection.UpdateOneAsync(
                    Builders<BsonDocument>.Filter.Eq("_id", parsed.RawId),
                    Builders<BsonDocument>.Update
                        .Set("Expires", expires)
                        .Set("ExpiryNotified", false),
                    cancellationToken: cancellationToken);
                extendedAny = true;
            }
            else if (parsed.IsActive(now))
            {
                extendedAny = true;
            }
        }

        if (!extendedAny)
        {
            await BoostSlotHelper.GrantAsync(
                mongoDatabase,
                userId,
                PremiumSubscriptionService.SubscriptionBoostSlots,
                expires,
                gift: false);
        }
    }

    public async Task RevokeSubscriptionSlotsAsync(long userId, CancellationToken cancellationToken = default)
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var docs = await BoostsCollection
            .Find(Builders<BsonDocument>.Filter.Eq("UserId", userId))
            .ToListAsync(cancellationToken);

        var affectedChannels = new HashSet<long>();
        var removedBoosts = new List<(long ChannelId, ParsedBoostDocument Boost)>();

        foreach (var doc in docs)
        {
            var parsed = BoostDocumentReader.Parse(doc);
            if (!parsed.IsUserSlot || !parsed.IsActive(now))
            {
                continue;
            }

            if (string.Equals(parsed.SlotOrigin, "gift", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            await BoostsCollection.UpdateOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", parsed.RawId),
                Builders<BsonDocument>.Update
                    .Set("Expires", now)
                    .Set("ExpiryNotified", true),
                cancellationToken: cancellationToken);

            if (parsed.ChannelId > 0)
            {
                affectedChannels.Add(parsed.ChannelId);
                removedBoosts.Add((parsed.ChannelId, parsed));
            }
        }

        foreach (var channelId in affectedChannels)
        {
            await SyncChannelBoostLevelAsync(channelId, cancellationToken);
        }

        foreach (var (channelId, boost) in removedBoosts)
        {
            await NotifyBotsBoostChangedAsync(channelId, boost, removed: true, cancellationToken);
        }
    }

    public async Task<List<ParsedBoostDocument>> GetUserActiveSlotsAsync(long userId, int? nowOverride = null,
        CancellationToken cancellationToken = default)
    {
        var now = nowOverride ?? (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var docs = await BoostsCollection
            .Find(Builders<BsonDocument>.Filter.Eq("UserId", userId))
            .ToListAsync(cancellationToken);

        return docs
            .Select(BoostDocumentReader.Parse)
            .Where(p => p.IsUserSlot && p.IsActive(now))
            .OrderBy(p => p.Slot)
            .ToList();
    }

    public async Task<int> GetUserActiveBoostCountAsync(long channelId, long userId,
        CancellationToken cancellationToken = default)
    {
        if (channelId <= 0 || userId <= 0)
        {
            return 0;
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var docs = await BoostsCollection.Find(
                Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Eq("ChannelId", channelId),
                    Builders<BsonDocument>.Filter.Eq("UserId", userId)))
            .ToListAsync(cancellationToken);

        var count = 0;
        foreach (var doc in docs)
        {
            var parsed = BoostDocumentReader.Parse(doc);
            if (parsed.IsUserSlot && parsed.IsActive(now))
            {
                count += parsed.Multiplier;
            }
        }

        return count;
    }

    public async Task<bool> HasUnrestrictBoostsAsync(IChannelReadModel channelReadModel, long userId,
        CancellationToken cancellationToken = default)
    {
        if (channelReadModel.Broadcast || channelReadModel.IsMonoforum)
        {
            return false;
        }

        var required = channelReadModel.BoostsToUnblockRestrictions;
        if (required <= 0)
        {
            return false;
        }

        var applied = await GetUserActiveBoostCountAsync(channelReadModel.ChannelId, userId, cancellationToken);
        return applied >= required;
    }

    public async Task<int> SyncChannelBoostLevelAsync(long channelId, CancellationToken cancellationToken = default)
    {
        if (channelId <= 0)
        {
            return 0;
        }

        var newLevel = await boostLevelCalculator.GetLevelAsync(channelId);
        channelBoostLevelCache.SetLevel(channelId, newLevel);

        try
        {
            var channel = await channelAppService.GetAsync((long?)channelId);
            if (channel != null && (channel.Level ?? 0) != newLevel)
            {
                await commandBus.PublishAsync(
                    new UpdateBoostLevelCommand(ChannelId.Create(channelId), newLevel),
                    cancellationToken);
                await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(channelId));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to emit UpdateBoostLevelCommand for channel {ChannelId} level {Level}",
                channelId, newLevel);
        }

        return newLevel;
    }

    public async Task NotifyBotsBoostChangedAsync(long channelId, ParsedBoostDocument boost, bool removed = false,
        CancellationToken cancellationToken = default)
    {
        if (channelId <= 0)
        {
            return;
        }

        try
        {
            var botMembers = await queryProcessor.ProcessAsync(
                new GetBotMembersByChannelIdQuery(channelId), cancellationToken);
            if (botMembers.Count == 0)
            {
                return;
            }

            var channelReadModel = await channelAppService.GetAsync((long?)channelId);
            if (channelReadModel == null)
            {
                return;
            }

            var botAdminIds = botMembers
                .Select(p => p.UserId)
                .Where(botId => channelReadModel.AdminList.Any(a => a.UserId == botId))
                .Distinct()
                .ToList();

            if (botAdminIds.Count == 0)
            {
                return;
            }

            var tlBoost = boost.ToTBoost(0, removed);
            var users = new List<IUser>();
            if (tlBoost.UserId is > 0)
            {
                var userList = await userConverterService.GetUserListAsync(RequestInfo.Empty, [tlBoost.UserId.Value]);
                if (userList != null)
                {
                    users.AddRange(userList);
                }
            }

            var peer = new TPeerChannel { ChannelId = channelId };
            foreach (var botId in botAdminIds)
            {
                var chats = new List<IChat>();
                var chat = await chatConverterService.GetChannelAsync(
                    RequestInfo.Empty with { UserId = botId },
                    channelId,
                    checkChannelMember: true,
                    channelMemberIsLeft: false,
                    layer: Layers.LayerLatest,
                    throwIfNotFound: false);
                if (chat != null)
                {
                    chats.Add(chat);
                }

                await botUpdatesSender.PushUpdateToBotAsync(
                    botId,
                    qts => new TUpdateBotChatBoost
                    {
                        Peer = peer,
                        Boost = tlBoost,
                        Qts = qts
                    },
                    users,
                    chats);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to notify bot admins of boost change on channel {ChannelId}", channelId);
        }
    }

    public async Task<IMyBoosts> BuildMyBoostsResponseAsync(IRequestInput input,
        IReadOnlyList<ParsedBoostDocument> activeSlots, int? nowOverride = null,
        CancellationToken cancellationToken = default)
    {
        var now = nowOverride ?? (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var myBoosts = new List<IMyBoost>(activeSlots.Count);
        var channelIds = new HashSet<long>();

        foreach (var slot in activeSlots)
        {
            if (slot.ChannelId > 0)
            {
                channelIds.Add(slot.ChannelId);
            }

            myBoosts.Add(slot.ToTMyBoost(now));
        }

        var channelIdList = channelIds.ToList();
        var channelMemberReadModels = channelIdList.Count == 0
            ? []
            : await queryProcessor.ProcessAsync(
                new GetChannelMemberListByChannelIdListQuery(input.UserId, channelIdList),
                cancellationToken);
        var chats = channelIdList.Count == 0
            ? []
            : await chatConverterService.GetChannelListAsync(input, channelIdList, channelMemberReadModels, input.Layer);

        return new TMyBoosts
        {
            MyBoosts = new TVector<IMyBoost>(myBoosts),
            Chats = new TVector<IChat>(chats),
            Users = new TVector<IUser>()
        };
    }

    public async Task RecordGiveawayBoostsAsync(string giveawayKey, long channelId, int giveawayMsgId,
        int winnersCount, int multiplier, int expiresAt, long? stars = null,
        CancellationToken cancellationToken = default)
    {
        if (channelId <= 0 || winnersCount <= 0 || multiplier <= 0)
        {
            return;
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var safeMsgId = giveawayMsgId > 0 ? giveawayMsgId : 1;
        var models = new List<WriteModel<BsonDocument>>(winnersCount);
        var parsedDocs = new List<ParsedBoostDocument>(winnersCount);

        for (var i = 0; i < winnersCount; i++)
        {
            var id = $"{giveawayKey}-boost-{i}";
            var doc = new BsonDocument
            {
                ["_id"] = id,
                ["ChannelId"] = channelId,
                ["UserId"] = 0L,
                ["Slot"] = 0,
                ["IsSlot"] = false,
                ["Date"] = now,
                ["Expires"] = expiresAt,
                ["Multiplier"] = multiplier,
                ["Gift"] = false,
                ["Giveaway"] = true,
                ["GiveawayMsgId"] = safeMsgId,
                ["Unclaimed"] = true,
                ["Source"] = "giveaway",
                ["GiveawayId"] = giveawayKey
            };

            if (stars is > 0)
            {
                doc["Stars"] = stars.Value;
            }

            models.Add(new ReplaceOneModel<BsonDocument>(
                Builders<BsonDocument>.Filter.Eq("_id", id), doc) { IsUpsert = true });
            parsedDocs.Add(BoostDocumentReader.Parse(doc));
        }

        await BoostsCollection.BulkWriteAsync(models, cancellationToken: cancellationToken);
        await SyncChannelBoostLevelAsync(channelId, cancellationToken);

        foreach (var parsed in parsedDocs)
        {
            await NotifyBotsBoostChangedAsync(channelId, parsed, removed: false, cancellationToken);
        }
    }

    public async Task RecordStarsGiveawayBoostAsync(string giveawayKey, long channelId, int giveawayMsgId,
        int yearlyBoosts, int expiresAt, long stars, CancellationToken cancellationToken = default)
    {
        if (channelId <= 0 || yearlyBoosts <= 0)
        {
            return;
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var safeMsgId = giveawayMsgId > 0 ? giveawayMsgId : 1;
        var id = $"{giveawayKey}-boost-0";
        var doc = new BsonDocument
        {
            ["_id"] = id,
            ["ChannelId"] = channelId,
            ["UserId"] = 0L,
            ["Slot"] = 0,
            ["IsSlot"] = false,
            ["Date"] = now,
            ["Expires"] = expiresAt,
            ["Multiplier"] = yearlyBoosts,
            ["Gift"] = false,
            ["Giveaway"] = true,
            ["GiveawayMsgId"] = safeMsgId,
            ["Unclaimed"] = false,
            ["Source"] = "giveaway",
            ["GiveawayId"] = giveawayKey,
            ["Stars"] = stars
        };

        await BoostsCollection.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", id),
            doc,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken: cancellationToken);

        await SyncChannelBoostLevelAsync(channelId, cancellationToken);
        await NotifyBotsBoostChangedAsync(channelId, BoostDocumentReader.Parse(doc), removed: false, cancellationToken);
    }

    public async Task RecordChannelGiftCodeBoostsAsync(long channelId, long creatorUserId,
        IReadOnlyList<(long RecipientUserId, string Slug)> recipients, int multiplier, int expiresAt,
        CancellationToken cancellationToken = default)
    {
        if (channelId <= 0 || recipients.Count == 0 || multiplier <= 0)
        {
            return;
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var models = new List<WriteModel<BsonDocument>>(recipients.Count);
        var parsedDocs = new List<ParsedBoostDocument>(recipients.Count);

        foreach (var (recipientUserId, slug) in recipients)
        {
            var id = $"gift-{slug}";
            var doc = new BsonDocument
            {
                ["_id"] = id,
                ["ChannelId"] = channelId,
                ["UserId"] = recipientUserId,
                ["CreatorUserId"] = creatorUserId,
                ["Slot"] = 0,
                ["IsSlot"] = false,
                ["Date"] = now,
                ["Expires"] = expiresAt,
                ["Multiplier"] = Math.Max(1, multiplier),
                ["Gift"] = true,
                ["Giveaway"] = false,
                ["Unclaimed"] = false,
                ["UsedGiftSlug"] = slug,
                ["SlugUsed"] = false,
                ["Source"] = "channel_gift"
            };

            models.Add(new ReplaceOneModel<BsonDocument>(
                Builders<BsonDocument>.Filter.Eq("_id", id), doc) { IsUpsert = true });
            parsedDocs.Add(BoostDocumentReader.Parse(doc));
        }

        await BoostsCollection.BulkWriteAsync(models, cancellationToken: cancellationToken);
        await SyncChannelBoostLevelAsync(channelId, cancellationToken);

        foreach (var parsed in parsedDocs)
        {
            await NotifyBotsBoostChangedAsync(channelId, parsed, removed: false, cancellationToken);
        }
    }

    public async Task FinalizeGiveawayBoostsAsync(string giveawayKey, long channelId, int giveawayMsgId,
        IReadOnlyList<(long WinnerUserId, string? GiftSlug, bool Unclaimed)> results,
        int multiplier, int expiresAt, long? stars = null, long creatorUserId = 0,
        CancellationToken cancellationToken = default)
    {
        if (channelId <= 0 || results.Count == 0)
        {
            return;
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var safeMsgId = giveawayMsgId > 0 ? giveawayMsgId : 1;
        var models = new List<WriteModel<BsonDocument>>(results.Count);
        var parsedDocs = new List<ParsedBoostDocument>(results.Count);

        for (var i = 0; i < results.Count; i++)
        {
            var (winnerUserId, giftSlug, unclaimed) = results[i];
            var id = $"{giveawayKey}-boost-{i}";
            var doc = new BsonDocument
            {
                ["_id"] = id,
                ["ChannelId"] = channelId,
                ["UserId"] = unclaimed ? 0L : winnerUserId,
                ["CreatorUserId"] = creatorUserId,
                ["Slot"] = 0,
                ["IsSlot"] = false,
                ["Date"] = now,
                ["Expires"] = expiresAt,
                ["Multiplier"] = Math.Max(1, multiplier),
                ["Gift"] = false,
                ["Giveaway"] = true,
                ["GiveawayMsgId"] = safeMsgId,
                ["Unclaimed"] = unclaimed,
                ["SlugUsed"] = false,
                ["Source"] = "giveaway",
                ["GiveawayId"] = giveawayKey
            };

            if (!string.IsNullOrEmpty(giftSlug))
            {
                doc["UsedGiftSlug"] = giftSlug;
            }

            if (stars is > 0)
            {
                doc["Stars"] = stars.Value;
            }

            models.Add(new ReplaceOneModel<BsonDocument>(
                Builders<BsonDocument>.Filter.Eq("_id", id), doc) { IsUpsert = true });
            parsedDocs.Add(BoostDocumentReader.Parse(doc));
        }

        await BoostsCollection.BulkWriteAsync(models, cancellationToken: cancellationToken);
        await SyncChannelBoostLevelAsync(channelId, cancellationToken);

        foreach (var parsed in parsedDocs)
        {
            await NotifyBotsBoostChangedAsync(channelId, parsed, removed: false, cancellationToken);
        }
    }

    public async Task UpdateGiveawayBoostMessageIdAsync(string giveawayKey, int giveawayMsgId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(giveawayKey) || giveawayMsgId <= 0)
        {
            return;
        }

        await BoostsCollection.UpdateManyAsync(
            Builders<BsonDocument>.Filter.Eq("GiveawayId", giveawayKey),
            Builders<BsonDocument>.Update.Set("GiveawayMsgId", giveawayMsgId),
            cancellationToken: cancellationToken);
    }

    public async Task MarkGiftCodeBoostClaimedAsync(string slug, long claimedByUserId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(slug) || claimedByUserId <= 0)
        {
            return;
        }

        var filter = Builders<BsonDocument>.Filter.Eq("UsedGiftSlug", slug);
        var doc = await BoostsCollection.Find(filter).FirstOrDefaultAsync(cancellationToken);
        if (doc == null)
        {
            return;
        }

        await BoostsCollection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", doc["_id"]),
            Builders<BsonDocument>.Update
                .Set("Unclaimed", false)
                .Set("SlugUsed", true)
                .Set("UserId", claimedByUserId),
            cancellationToken: cancellationToken);

        var updated = await BoostsCollection.Find(Builders<BsonDocument>.Filter.Eq("_id", doc["_id"]))
            .FirstOrDefaultAsync(cancellationToken);
        if (updated != null)
        {
            var parsed = BoostDocumentReader.Parse(updated);
            if (parsed.ChannelId > 0)
            {
                await NotifyBotsBoostChangedAsync(parsed.ChannelId, parsed, removed: false, cancellationToken);
            }
        }
    }

    public async Task<int> ProcessExpiredChannelBoostsAsync(CancellationToken cancellationToken = default)
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var candidates = await BoostsCollection
            .Find(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Gt("ChannelId", 0L),
                Builders<BsonDocument>.Filter.Ne("ExpiryNotified", true)))
            .Limit(500)
            .ToListAsync(cancellationToken);

        var affectedChannels = new HashSet<long>();
        var expiredCount = 0;

        foreach (var doc in candidates)
        {
            var parsed = BoostDocumentReader.Parse(doc);
            if (parsed.ChannelId <= 0 || parsed.IsActive(now))
            {
                continue;
            }

            var claim = await BoostsCollection.UpdateOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", parsed.RawId) &
                Builders<BsonDocument>.Filter.Ne("ExpiryNotified", true),
                Builders<BsonDocument>.Update.Set("ExpiryNotified", true),
                cancellationToken: cancellationToken);

            if (claim.ModifiedCount == 0)
            {
                continue;
            }

            affectedChannels.Add(parsed.ChannelId);
            await NotifyBotsBoostChangedAsync(parsed.ChannelId, parsed, removed: true, cancellationToken);
            expiredCount++;
        }

        foreach (var channelId in affectedChannels)
        {
            await SyncChannelBoostLevelAsync(channelId, cancellationToken);
        }

        return expiredCount;
    }

    private async Task<(long? ExpiresAt, bool GrantBoostSlots)> GetPremiumTermInfoAsync(long userId, CancellationToken cancellationToken)
    {
        var doc = await mongoDatabase.GetCollection<BsonDocument>(PremiumSubscriptionService.CollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("_id", PremiumSubscriptionService.DocumentId(userId)))
            .FirstOrDefaultAsync(cancellationToken);

        if (doc == null || !BoostDocumentReader.GetBool(doc, "Active"))
        {
            return (null, true);
        }

        // Channel giveaway / direct channel gift code subscriptions store GrantBoostSlots=false so
        // EnsureSubscriptionSlotsAsync does not mint 4 duplicate personal boost slots on top of the
        // 4 boosts already granted to the channel.
        var grantSlots = !doc.TryGetValue("GrantBoostSlots", out var gs) || gs.IsBsonNull || gs.ToBoolean();
        long? expiresAt = doc.Contains("ExpiresAt") ? BoostDocumentReader.GetInt64(doc, "ExpiresAt") : null;
        return (expiresAt, grantSlots);
    }
}
