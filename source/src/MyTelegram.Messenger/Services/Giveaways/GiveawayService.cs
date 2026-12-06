using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Premium;

namespace MyTelegram.Messenger.Services.Giveaways;

/// <inheritdoc />
public sealed class GiveawayService(
    IMongoDatabase mongoDatabase,
    IMessageAppService messageAppService,
    IIdGenerator idGenerator,
    IBoostService boostService,
    IAppConfigHelper appConfigHelper,
    ILogger<GiveawayService> logger) : IGiveawayService, ITransientDependency
{
    private const long NotificationServiceUserId = 777000;

    private IMongoCollection<BsonDocument> Giveaways =>
        mongoDatabase.GetCollection<BsonDocument>(GiveawayDocumentReader.GiveawaysCollectionName);

    private IMongoCollection<BsonDocument> GiftCodes =>
        mongoDatabase.GetCollection<BsonDocument>(GiveawayDocumentReader.GiftCodesCollectionName);

    public async Task<GiveawayLaunchResult> LaunchPremiumGiveawayAsync(
        IRequestInput input,
        ValidatedPremiumGiveaway validated,
        BsonValue? prepaidDocumentId = null,
        long? prepaidGiveawayId = null,
        long? prepaidPurchasedBy = null,
        CancellationToken cancellationToken = default)
    {
        var channelId = validated.BoostChannel.ChannelId;
        var existing = await TryFindDuplicateByRandomIdAsync(input.UserId, channelId, validated.RandomId, cancellationToken);
        if (existing != null)
        {
            return new GiveawayLaunchResult(existing.GiveawayKey, channelId, existing.LaunchActionMsgId, existing.MsgId, true);
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var actionMsgId = await idGenerator.NextIdAsync(IdType.MessageId, channelId);
        var launchMsgId = await idGenerator.NextIdAsync(IdType.MessageId, channelId);
        var messageRandomId = validated.RandomId != 0 ? validated.RandomId : Random.Shared.NextInt64();
        var actionRandomId = Random.Shared.NextInt64();

        var perPremiumBoosts = appConfigHelper.GetInt32Value("giveaway_boosts_per_premium", 4);
        var totalBoosts = validated.Winners * perPremiumBoosts;
        var durationSeconds = PremiumDuration.DaysFromMonths(validated.Months) * 86400;
        var boostExpiresAt = now + durationSeconds;

        string giveawayKey;
        if (prepaidDocumentId != null && !prepaidDocumentId.IsBsonNull)
        {
            giveawayKey = prepaidDocumentId.ToString() ?? string.Empty;
            var update = Builders<BsonDocument>.Update
                .Set("Status", "active")
                .Set("Type", "premium")
                .Set("MsgId", launchMsgId)
                .Set("LaunchActionMsgId", actionMsgId)
                .Set("MessageRandomId", messageRandomId)
                .Set("PurposeRandomId", validated.RandomId)
                .Set("RandomId", validated.RandomId)
                .Set("StartDate", now)
                .Set("UntilDate", validated.UntilDate)
                .Set("Winners", validated.Winners)
                .Set("Months", validated.Months)
                .Set("Boosts", totalBoosts)
                .Set("OnlyNewSubscribers", validated.OnlyNewSubscribers)
                .Set("WinnersAreVisible", validated.WinnersAreVisible)
                .Set("PrizeDescription", validated.PrizeDescription != null ? (BsonValue)validated.PrizeDescription : BsonNull.Value)
                .Set("AdditionalChannels", new BsonArray(validated.AdditionalChannelIds))
                .Set("CountriesIso2", new BsonArray(validated.CountriesIso2))
                .Set("CreatedBy", input.UserId)
                .Set("Currency", validated.Currency)
                .Set("Amount", validated.Amount)
                .Set("LaunchedAt", DateTime.UtcNow);

            await Giveaways.UpdateOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", prepaidDocumentId),
                update,
                cancellationToken: cancellationToken);
        }
        else
        {
            giveawayKey = $"giveaway-{Guid.NewGuid():N}";
            var giveawayId = prepaidGiveawayId ?? Random.Shared.NextInt64(1, long.MaxValue);
            var doc = new BsonDocument
            {
                ["_id"] = giveawayKey,
                ["GiveawayId"] = giveawayId,
                ["ChannelId"] = channelId,
                ["MsgId"] = launchMsgId,
                ["LaunchActionMsgId"] = actionMsgId,
                ["MessageRandomId"] = messageRandomId,
                ["PurposeRandomId"] = validated.RandomId,
                ["RandomId"] = validated.RandomId,
                ["Type"] = "premium",
                ["Status"] = "active",
                ["Winners"] = validated.Winners,
                ["Months"] = validated.Months,
                ["Boosts"] = totalBoosts,
                ["StartDate"] = now,
                ["UntilDate"] = validated.UntilDate,
                ["OnlyNewSubscribers"] = validated.OnlyNewSubscribers,
                ["WinnersAreVisible"] = validated.WinnersAreVisible,
                ["PrizeDescription"] = validated.PrizeDescription != null ? (BsonValue)validated.PrizeDescription : BsonNull.Value,
                ["AdditionalChannels"] = new BsonArray(validated.AdditionalChannelIds),
                ["CountriesIso2"] = new BsonArray(validated.CountriesIso2),
                ["CreatedBy"] = input.UserId,
                ["PurchasedBy"] = prepaidPurchasedBy ?? input.UserId,
                ["Currency"] = validated.Currency,
                ["Amount"] = validated.Amount,
                ["CreatedAt"] = DateTime.UtcNow
            };

            await Giveaways.InsertOneAsync(doc, cancellationToken: cancellationToken);
        }

        // Record giveaway boosts immediately with the exact pre-allocated launchMsgId.
        await boostService.RecordGiveawayBoostsAsync(
            giveawayKey,
            channelId,
            launchMsgId,
            validated.Winners,
            perPremiumBoosts,
            boostExpiresAt,
            stars: null,
            cancellationToken: cancellationToken);

        var allChannels = new TVector<long> { channelId };
        foreach (var extra in validated.AdditionalChannelIds)
        {
            allChannels.Add(extra);
        }

        var media = new TMessageMediaGiveaway
        {
            OnlyNewSubscribers = validated.OnlyNewSubscribers,
            WinnersAreVisible = validated.WinnersAreVisible,
            Channels = allChannels,
            CountriesIso2 = validated.CountriesIso2.Count > 0 ? new TVector<string>(validated.CountriesIso2) : null,
            PrizeDescription = validated.PrizeDescription,
            Quantity = validated.Winners,
            Months = validated.Months,
            Stars = null,
            UntilDate = validated.UntilDate
        };

        await SendGiveawayLaunchMessagesAsync(
            input,
            validated.BoostChannel,
            actionMsgId,
            actionRandomId,
            launchMsgId,
            messageRandomId,
            launchActionStars: null,
            media);

        logger.LogInformation(
            "Launched Premium giveaway {GiveawayKey}: channel={ChannelId} launchMsgId={LaunchMsgId} winners={Winners} months={Months} until={UntilDate}",
            giveawayKey, channelId, launchMsgId, validated.Winners, validated.Months, validated.UntilDate);

        return new GiveawayLaunchResult(giveawayKey, channelId, actionMsgId, launchMsgId, false);
    }

    public async Task<GiveawayLaunchResult> LaunchStarsGiveawayAsync(
        IRequestInput input,
        ValidatedStarsGiveaway validated,
        BsonValue? prepaidDocumentId = null,
        long? prepaidGiveawayId = null,
        long? prepaidPurchasedBy = null,
        CancellationToken cancellationToken = default)
    {
        var channelId = validated.BoostChannel.ChannelId;
        var existing = await TryFindDuplicateByRandomIdAsync(input.UserId, channelId, validated.RandomId, cancellationToken);
        if (existing != null)
        {
            return new GiveawayLaunchResult(existing.GiveawayKey, channelId, existing.LaunchActionMsgId, existing.MsgId, true);
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var actionMsgId = await idGenerator.NextIdAsync(IdType.MessageId, channelId);
        var launchMsgId = await idGenerator.NextIdAsync(IdType.MessageId, channelId);
        var messageRandomId = validated.RandomId != 0 ? validated.RandomId : Random.Shared.NextInt64();
        var actionRandomId = Random.Shared.NextInt64();
        var boostExpiresAt = now + 365 * 86400;

        string giveawayKey;
        if (prepaidDocumentId != null && !prepaidDocumentId.IsBsonNull)
        {
            giveawayKey = prepaidDocumentId.ToString() ?? string.Empty;
            var update = Builders<BsonDocument>.Update
                .Set("Status", "active")
                .Set("Type", "stars")
                .Set("MsgId", launchMsgId)
                .Set("LaunchActionMsgId", actionMsgId)
                .Set("MessageRandomId", messageRandomId)
                .Set("PurposeRandomId", validated.RandomId)
                .Set("RandomId", validated.RandomId)
                .Set("StartDate", now)
                .Set("UntilDate", validated.UntilDate)
                .Set("Winners", validated.Winners)
                .Set("Stars", validated.Stars)
                .Set("PerUserStars", validated.PerUserStars)
                .Set("Boosts", validated.YearlyBoosts)
                .Set("OnlyNewSubscribers", validated.OnlyNewSubscribers)
                .Set("WinnersAreVisible", validated.WinnersAreVisible)
                .Set("PrizeDescription", validated.PrizeDescription != null ? (BsonValue)validated.PrizeDescription : BsonNull.Value)
                .Set("AdditionalChannels", new BsonArray(validated.AdditionalChannelIds))
                .Set("CountriesIso2", new BsonArray(validated.CountriesIso2))
                .Set("CreatedBy", input.UserId)
                .Set("Currency", validated.Currency)
                .Set("Amount", validated.Amount)
                .Set("LaunchedAt", DateTime.UtcNow);

            await Giveaways.UpdateOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", prepaidDocumentId),
                update,
                cancellationToken: cancellationToken);
        }
        else
        {
            giveawayKey = $"giveaway-{Guid.NewGuid():N}";
            var giveawayId = prepaidGiveawayId ?? Random.Shared.NextInt64(1, long.MaxValue);
            var doc = new BsonDocument
            {
                ["_id"] = giveawayKey,
                ["GiveawayId"] = giveawayId,
                ["ChannelId"] = channelId,
                ["MsgId"] = launchMsgId,
                ["LaunchActionMsgId"] = actionMsgId,
                ["MessageRandomId"] = messageRandomId,
                ["PurposeRandomId"] = validated.RandomId,
                ["RandomId"] = validated.RandomId,
                ["Type"] = "stars",
                ["Status"] = "active",
                ["Winners"] = validated.Winners,
                ["Stars"] = validated.Stars,
                ["PerUserStars"] = validated.PerUserStars,
                ["Boosts"] = validated.YearlyBoosts,
                ["StartDate"] = now,
                ["UntilDate"] = validated.UntilDate,
                ["OnlyNewSubscribers"] = validated.OnlyNewSubscribers,
                ["WinnersAreVisible"] = validated.WinnersAreVisible,
                ["PrizeDescription"] = validated.PrizeDescription != null ? (BsonValue)validated.PrizeDescription : BsonNull.Value,
                ["AdditionalChannels"] = new BsonArray(validated.AdditionalChannelIds),
                ["CountriesIso2"] = new BsonArray(validated.CountriesIso2),
                ["CreatedBy"] = input.UserId,
                ["PurchasedBy"] = prepaidPurchasedBy ?? input.UserId,
                ["Currency"] = validated.Currency,
                ["Amount"] = validated.Amount,
                ["CreatedAt"] = DateTime.UtcNow
            };

            await Giveaways.InsertOneAsync(doc, cancellationToken: cancellationToken);
        }

        // Stars giveaways always grant exactly yearly_boosts boosts in a single channel boost entry.
        await boostService.RecordStarsGiveawayBoostAsync(
            giveawayKey,
            channelId,
            launchMsgId,
            validated.YearlyBoosts,
            boostExpiresAt,
            validated.Stars,
            cancellationToken);

        var allChannels = new TVector<long> { channelId };
        foreach (var extra in validated.AdditionalChannelIds)
        {
            allChannels.Add(extra);
        }

        var media = new TMessageMediaGiveaway
        {
            OnlyNewSubscribers = validated.OnlyNewSubscribers,
            WinnersAreVisible = validated.WinnersAreVisible,
            Channels = allChannels,
            CountriesIso2 = validated.CountriesIso2.Count > 0 ? new TVector<string>(validated.CountriesIso2) : null,
            PrizeDescription = validated.PrizeDescription,
            Quantity = validated.Winners,
            Months = null,
            Stars = validated.Stars,
            UntilDate = validated.UntilDate
        };

        await SendGiveawayLaunchMessagesAsync(
            input,
            validated.BoostChannel,
            actionMsgId,
            actionRandomId,
            launchMsgId,
            messageRandomId,
            launchActionStars: validated.Stars,
            media);

        logger.LogInformation(
            "Launched Stars giveaway {GiveawayKey}: channel={ChannelId} launchMsgId={LaunchMsgId} stars={Stars} winners={Winners} perUser={PerUserStars} boosts={Boosts} until={UntilDate}",
            giveawayKey, channelId, launchMsgId, validated.Stars, validated.Winners, validated.PerUserStars, validated.YearlyBoosts, validated.UntilDate);

        return new GiveawayLaunchResult(giveawayKey, channelId, actionMsgId, launchMsgId, false);
    }

    public async Task<List<string>> DeliverChannelGiftCodesAsync(
        IRequestInput input,
        long boostChannelId,
        IReadOnlyList<long> recipientUserIds,
        int months,
        string currency,
        long totalAmount,
        ITextWithEntities? message,
        CancellationToken cancellationToken = default)
    {
        if (recipientUserIds.Count == 0)
        {
            return [];
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var days = PremiumDuration.DaysFromMonths(months);
        var perPremiumBoosts = appConfigHelper.GetInt32Value("giveaway_boosts_per_premium", 4);
        var expiresAt = now + days * 86400;
        var perUserAmount = totalAmount > 0 ? totalAmount / recipientUserIds.Count : 0L;

        var slugs = new List<string>(recipientUserIds.Count);
        var boostEntries = new List<(long RecipientUserId, string Slug)>(recipientUserIds.Count);
        var codeDocs = new List<BsonDocument>(recipientUserIds.Count);

        foreach (var recipientId in recipientUserIds)
        {
            var slug = GiveawayDocumentReader.GenerateGiftSlug();
            slugs.Add(slug);
            boostEntries.Add((recipientId, slug));

            codeDocs.Add(new BsonDocument
            {
                ["_id"] = slug,
                ["Slug"] = slug,
                ["ChannelId"] = boostChannelId,
                ["FromUserId"] = input.UserId,
                ["ToId"] = recipientId,
                ["ViaGiveaway"] = false,
                ["Unclaimed"] = false,
                ["Months"] = months,
                ["Days"] = days,
                ["Date"] = now,
                ["Used"] = false,
                ["UsedDate"] = BsonNull.Value,
                ["UsedBy"] = BsonNull.Value,
                ["Currency"] = currency,
                ["Amount"] = perUserAmount
            });
        }

        await GiftCodes.InsertManyAsync(codeDocs, cancellationToken: cancellationToken);

        await boostService.RecordChannelGiftCodeBoostsAsync(
            boostChannelId,
            input.UserId,
            boostEntries,
            perPremiumBoosts,
            expiresAt,
            cancellationToken);

        var boostPeer = new TPeerChannel { ChannelId = boostChannelId };
        for (var i = 0; i < recipientUserIds.Count; i++)
        {
            var recipientId = recipientUserIds[i];
            var slug = slugs[i];
            var action = new TMessageActionGiftCode
            {
                ViaGiveaway = false,
                Unclaimed = false,
                BoostPeer = boostPeer,
                Days = days,
                Slug = slug,
                Currency = !string.IsNullOrEmpty(currency) ? currency : null,
                Amount = !string.IsNullOrEmpty(currency) && perUserAmount > 0 ? perUserAmount : null,
                Message = message
            };

            var sendInput = new SendMessageInput(
                input.ToRequestInfo() with { ReqMsgId = 0, RequestId = Guid.NewGuid(), UserId = NotificationServiceUserId },
                NotificationServiceUserId,
                new Peer(PeerType.User, recipientId),
                string.Empty,
                Random.Shared.NextInt64(),
                sendMessageType: SendMessageType.MessageService,
                messageType: MessageType.Text,
                messageAction: action);

            await messageAppService.SendMessageAsync([sendInput]);
        }

        logger.LogInformation(
            "Delivered {Count} direct channel gift codes: channel={ChannelId} from={UserId} months={Months}",
            slugs.Count, boostChannelId, input.UserId, months);

        return slugs;
    }

    private async Task SendGiveawayLaunchMessagesAsync(
        IRequestInput input,
        IChannelReadModel boostChannel,
        int actionMsgId,
        long actionRandomId,
        int launchMsgId,
        long messageRandomId,
        long? launchActionStars,
        TMessageMediaGiveaway media)
    {
        var channelId = boostChannel.ChannelId;
        var targetPeer = new Peer(PeerType.Channel, channelId);
        // Supergroups post giveaway announcements as the supergroup itself; broadcast channels use post=true.
        var sendAs = boostChannel.Broadcast ? null : channelId.ToChannelPeer();

        var launchAction = new TMessageActionGiveawayLaunch
        {
            Stars = launchActionStars
        };

        var actionInput = new SendMessageInput(
            input.ToRequestInfo() with { ReqMsgId = 0, RequestId = Guid.NewGuid() },
            input.UserId,
            targetPeer,
            string.Empty,
            actionRandomId,
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: launchAction,
            sendAs: sendAs,
            messageId: actionMsgId);

        var mediaInput = new SendMessageInput(
            input.ToRequestInfo() with { ReqMsgId = 0, RequestId = Guid.NewGuid() },
            input.UserId,
            targetPeer,
            string.Empty,
            messageRandomId,
            sendMessageType: SendMessageType.Media,
            messageType: MessageType.Text,
            media: media,
            sendAs: sendAs,
            messageId: launchMsgId);

        // Send sequentially so actionMsgId precedes launchMsgId in channel history and pts order.
        await messageAppService.SendMessageAsync([actionInput]);
        await messageAppService.SendMessageAsync([mediaInput]);
    }

    private async Task<ParsedGiveawayDocument?> TryFindDuplicateByRandomIdAsync(
        long creatorUserId,
        long channelId,
        long randomId,
        CancellationToken cancellationToken)
    {
        if (randomId == 0)
        {
            return null;
        }

        var fb = Builders<BsonDocument>.Filter;
        var filter = fb.And(
            fb.Eq("ChannelId", channelId),
            fb.Eq("CreatedBy", creatorUserId),
            fb.Ne("Status", "prepaid"),
            fb.Or(
                fb.Eq("PurposeRandomId", randomId),
                fb.Eq("RandomId", randomId)));

        var doc = await Giveaways.Find(filter).FirstOrDefaultAsync(cancellationToken);
        return doc != null ? GiveawayDocumentReader.Parse(doc) : null;
    }
}
