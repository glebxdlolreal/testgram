using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Extensions;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.Premium;

namespace MyTelegram.Messenger.Services.Giveaways;

/// <summary>
/// Completes expired giveaways: claims an atomic lease, selects eligible participants,
/// distributes Premium gift codes or Stars prizes (plus unclaimed codes / Stars refunds to creator),
/// updates channel boosts, and publishes <c>messageMediaGiveawayResults</c> or <c>messageActionGiveawayResults</c>.
/// See https://corefork.telegram.org/api/giveaways
/// </summary>
public interface IGiveawayCompletionProcessor
{
    Task<int> ProcessDueGiveawaysAsync(CancellationToken cancellationToken = default);
    Task<bool> CompleteGiveawayByIdAsync(BsonValue rawId, CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class GiveawayCompletionProcessor(
    IMongoDatabase mongoDatabase,
    IMessageAppService messageAppService,
    IIdGenerator idGenerator,
    IBoostService boostService,
    IChannelAppService channelAppService,
    ICountryHelper countryHelper,
    IAppConfigHelper appConfigHelper,
    IObjectMessageSender objectMessageSender,
    ILogger<GiveawayCompletionProcessor> logger) : IGiveawayCompletionProcessor, ITransientDependency
{
    private const long NotificationServiceUserId = 777000;
    private const int LeaseDurationSeconds = 120;
    private const int MaxPublicWinnersInResultsMedia = 100;

    public async Task<int> ProcessDueGiveawaysAsync(CancellationToken cancellationToken = default)
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var giveawayCol = mongoDatabase.GetCollection<BsonDocument>(GiveawayDocumentReader.GiveawaysCollectionName);
        var fb = Builders<BsonDocument>.Filter;
        var filter = fb.Or(
            fb.Eq("Status", "active"),
            fb.And(fb.Eq("Status", "completing"), fb.Lte("ClaimedUntil", now)));

        var candidates = await giveawayCol.Find(filter).ToListAsync(cancellationToken);
        var completed = 0;
        foreach (var doc in candidates)
        {
            var parsed = GiveawayDocumentReader.Parse(doc);
            if (parsed.UntilDate > 0 && parsed.UntilDate <= now)
            {
                if (await CompleteGiveawayByIdAsync(parsed.RawId, cancellationToken))
                {
                    completed++;
                }
            }
        }

        return completed;
    }

    public async Task<bool> CompleteGiveawayByIdAsync(BsonValue rawId, CancellationToken cancellationToken = default)
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var giveawayCol = mongoDatabase.GetCollection<BsonDocument>(GiveawayDocumentReader.GiveawaysCollectionName);
        var fb = Builders<BsonDocument>.Filter;

        // Atomically claim a lease so concurrent workers or instances cannot double-complete a giveaway.
        var claimFilter = fb.And(
            fb.Eq("_id", rawId),
            fb.Or(
                fb.Eq("Status", "active"),
                fb.And(fb.Eq("Status", "completing"), fb.Lte("ClaimedUntil", now))));

        var claimed = await giveawayCol.FindOneAndUpdateAsync(
            claimFilter,
            Builders<BsonDocument>.Update
                .Set("Status", "completing")
                .Set("ClaimedUntil", now + LeaseDurationSeconds),
            new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After },
            cancellationToken);

        if (claimed == null)
        {
            return false;
        }

        try
        {
            return await CompleteClaimedGiveawayAsync(claimed, now, cancellationToken);
        }
        catch
        {
            // Only preparation is retryable. A payout may already have credited wallets.
            await giveawayCol.UpdateOneAsync(
                fb.And(fb.Eq("_id", rawId), fb.Eq("Status", "completing"),
                    fb.Eq("ClaimedUntil", now + LeaseDurationSeconds)),
                Builders<BsonDocument>.Update
                    .Set("Status", "active")
                    .Set("ClaimedUntil", 0),
                cancellationToken: CancellationToken.None);
            throw;
        }
    }

    private async Task<bool> CompleteClaimedGiveawayAsync(BsonDocument doc, int now, CancellationToken cancellationToken)
    {
        var giveawayCol = mongoDatabase.GetCollection<BsonDocument>(GiveawayDocumentReader.GiveawaysCollectionName);
        var parsed = GiveawayDocumentReader.Parse(doc);
        var plannedWinners = Math.Max(1, parsed.Winners);

        // Recover launchMsgId for any legacy document that was written with MsgId = 0.
        var launchMsgId = parsed.MsgId;
        if (launchMsgId <= 0 && parsed.MessageRandomId != 0)
        {
            var msgCol = mongoDatabase.GetCollection<BsonDocument>("eventflow-messagereadmodel");
            var msgDoc = await msgCol.Find(
                Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Eq("OwnerPeerId", parsed.ChannelId),
                    Builders<BsonDocument>.Filter.Eq("RandomId", parsed.MessageRandomId)))
                .FirstOrDefaultAsync(cancellationToken);

            if (msgDoc != null)
            {
                launchMsgId = GiveawayDocumentReader.GetInt32(msgDoc, "MessageId");
                if (launchMsgId > 0)
                {
                    await giveawayCol.UpdateOneAsync(
                        Builders<BsonDocument>.Filter.Eq("_id", parsed.RawId),
                        Builders<BsonDocument>.Update.Set("MsgId", launchMsgId),
                        cancellationToken: cancellationToken);
                    await boostService.UpdateGiveawayBoostMessageIdAsync(parsed.GiveawayKey, launchMsgId, cancellationToken);
                }
            }
        }

        var allChannelIds = new List<long>(1 + parsed.AdditionalChannels.Count) { parsed.ChannelId };
        foreach (var extra in parsed.AdditionalChannels)
        {
            if (!allChannelIds.Contains(extra))
            {
                allChannelIds.Add(extra);
            }
        }

        var channels = await channelAppService.GetListAsync(allChannelIds);
        var channelsById = channels.ToDictionary(c => c.ChannelId);
        channelsById.TryGetValue(parsed.ChannelId, out var mainChannel);
        var lease = Builders<BsonDocument>.Filter;
        var owned = lease.And(lease.Eq("_id", parsed.RawId), lease.Eq("Status", "completing"),
            lease.Eq("ClaimedUntil", now + LeaseDurationSeconds));
        // GetListAsync omits deleted channels. Never reroll or refund an orphaned giveaway.
        if (mainChannel is null or { IsDeleted: true })
        {
            await giveawayCol.UpdateOneAsync(owned, Builders<BsonDocument>.Update
                .Set("Status", "review").Set("ReviewReason", "channel_unavailable").Set("ClaimedUntil", 0),
                cancellationToken: cancellationToken);
            logger.LogWarning("Giveaway {GiveawayKey} requires reconciliation: channel unavailable", parsed.GiveawayKey);
            return false;
        }

        var eligibleUserIds = await SelectEligibleParticipantsAsync(
            parsed, allChannelIds, channelsById, cancellationToken);

        var winners = PickRandomWinners(eligibleUserIds, plannedWinners);
        var unclaimedCount = Math.Max(0, plannedWinners - winners.Count);

        logger.LogInformation(
            "Completing giveaway {GiveawayKey} (type={Type}, channel={ChannelId}, launchMsgId={LaunchMsgId}): eligible={Eligible}, winners={Winners}/{Planned}, unclaimed={Unclaimed}",
            parsed.GiveawayKey, parsed.Type, parsed.ChannelId, launchMsgId, eligibleUserIds.Count, winners.Count, plannedWinners, unclaimedCount);

        // Fence the non-idempotent phase before the first transfer. A crash or failed
        // results post must leave a recoverable record, not schedule another draw.
        var payout = await giveawayCol.UpdateOneAsync(owned, Builders<BsonDocument>.Update
            .Set("Status", "distributing").Set("PayoutStartedAt", now)
            .Set("WinnerUserIds", new BsonArray(winners)).Set("UnclaimedCount", unclaimedCount),
            cancellationToken: cancellationToken);
        if (payout.ModifiedCount != 1)
        {
            return false;
        }

        long perUserStars = 0;
        if (parsed.IsStars)
        {
            perUserStars = GiveawayDocumentReader.ComputePerUserStars(parsed.Stars, plannedWinners, parsed.PerUserStars);
            await DistributeStarsPrizesAsync(parsed, launchMsgId, winners, perUserStars, unclaimedCount, now, cancellationToken);
        }
        else
        {
            await DistributePremiumPrizesAsync(parsed, launchMsgId, winners, unclaimedCount, now, cancellationToken);
        }

        var resultsMsgId = await PublishGiveawayResultsMessageAsync(
            parsed, mainChannel, launchMsgId, winners, unclaimedCount, now);

        await giveawayCol.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", parsed.RawId),
            Builders<BsonDocument>.Update
                .Set("Status", "finished")
                .Set("FinishedAt", now)
                .Set("ResultsMsgId", resultsMsgId)
                .Set("WinnerUserIds", new BsonArray(winners))
                .Set("WinnersList", new BsonArray(winners))
                .Set("UnclaimedCount", unclaimedCount)
                .Set("PerUserStars", perUserStars)
                .Set("ClaimedUntil", 0),
            cancellationToken: cancellationToken);
        return true;
    }

    private async Task<List<long>> SelectEligibleParticipantsAsync(
        ParsedGiveawayDocument parsed,
        List<long> allChannelIds,
        Dictionary<long, IChannelReadModel> channelsById,
        CancellationToken cancellationToken)
    {
        // Creators and administrators of ANY participating channel (main or additional) cannot win.
        var disallowedUserIds = new HashSet<long>();
        foreach (var cid in allChannelIds)
        {
            if (channelsById.TryGetValue(cid, out var ch))
            {
                if (ch.CreatorId > 0)
                {
                    disallowedUserIds.Add(ch.CreatorId);
                }

                foreach (var admin in ch.AdminList)
                {
                    disallowedUserIds.Add(admin.UserId);
                }
            }
        }

        var memberCol = mongoDatabase.GetCollection<BsonDocument>("eventflow-channelmemberreadmodel");
        var fb = Builders<BsonDocument>.Filter;

        var mainMemberDocs = await memberCol.Find(
            fb.And(
                fb.Eq("ChannelId", parsed.ChannelId),
                fb.Ne("Left", true),
                fb.Ne("Kicked", true)))
            .ToListAsync(cancellationToken);

        var eligibleSet = new HashSet<long>();
        foreach (var memberDoc in mainMemberDocs)
        {
            var uid = GiveawayDocumentReader.GetInt64(memberDoc, "UserId");
            if (uid <= 0 || disallowedUserIds.Contains(uid) || PeerKindHelper.IsSystemUserId(uid))
            {
                continue;
            }

            if (parsed.OnlyNewSubscribers && !JoinedAfterStart(memberDoc, parsed.StartDate))
            {
                continue;
            }

            eligibleSet.Add(uid);
        }

        foreach (var addChannelId in parsed.AdditionalChannels)
        {
            if (eligibleSet.Count == 0)
            {
                break;
            }

            var addMemberDocs = await memberCol.Find(
                fb.And(
                    fb.Eq("ChannelId", addChannelId),
                    fb.In("UserId", eligibleSet),
                    fb.Ne("Left", true),
                    fb.Ne("Kicked", true)))
                .ToListAsync(cancellationToken);

            var validInAddChannel = new HashSet<long>();
            foreach (var memberDoc in addMemberDocs)
            {
                var uid = GiveawayDocumentReader.GetInt64(memberDoc, "UserId");
                if (parsed.OnlyNewSubscribers && !JoinedAfterStart(memberDoc, parsed.StartDate))
                {
                    continue;
                }

                validInAddChannel.Add(uid);
            }

            eligibleSet.IntersectWith(validInAddChannel);
        }

        if (eligibleSet.Count == 0)
        {
            return [];
        }

        var userCol = mongoDatabase.GetCollection<BsonDocument>("eventflow-userreadmodel");
        var userDocs = await userCol.Find(fb.In("UserId", eligibleSet)).ToListAsync(cancellationToken);

        var allowedCountries = parsed.CountriesIso2.Count > 0
            ? new HashSet<string>(parsed.CountriesIso2, StringComparer.OrdinalIgnoreCase)
            : null;

        var finalEligible = new List<long>(userDocs.Count);
        foreach (var userDoc in userDocs)
        {
            var uid = GiveawayDocumentReader.GetInt64(userDoc, "UserId");
            if (uid <= 0 || !eligibleSet.Contains(uid))
            {
                continue;
            }

            if (GiveawayDocumentReader.GetBool(userDoc, "Bot") ||
                GiveawayDocumentReader.GetBool(userDoc, "IsDeleted"))
            {
                continue;
            }

            if (allowedCountries != null)
            {
                var phone = GiveawayDocumentReader.GetString(userDoc, "PhoneNumber");
                var iso2 = GiveawayDocumentReader.ResolveCountryIso2(countryHelper, phone);
                if (string.IsNullOrEmpty(iso2) || !allowedCountries.Contains(iso2))
                {
                    continue;
                }
            }

            finalEligible.Add(uid);
        }

        return finalEligible;
    }

    private static bool JoinedAfterStart(BsonDocument memberDoc, int startDate)
    {
        if (startDate <= 0)
        {
            return true;
        }

        var joinDate = GiveawayDocumentReader.GetTimestamp(memberDoc, "Date");
        if (joinDate == 0)
        {
            joinDate = GiveawayDocumentReader.GetTimestamp(memberDoc, "JoinDate");
        }

        return joinDate >= startDate;
    }

    private static List<long> PickRandomWinners(List<long> eligible, int plannedWinners)
    {
        if (eligible.Count == 0 || plannedWinners <= 0)
        {
            return [];
        }

        var pool = new List<long>(eligible);
        var count = Math.Min(plannedWinners, pool.Count);
        for (var i = 0; i < count; i++)
        {
            var j = RandomNumberGenerator.GetInt32(i, pool.Count);
            (pool[i], pool[j]) = (pool[j], pool[i]);
        }

        return pool.GetRange(0, count);
    }

    private async Task DistributeStarsPrizesAsync(
        ParsedGiveawayDocument parsed,
        int launchMsgId,
        List<long> winners,
        long perUserStars,
        int unclaimedCount,
        int now,
        CancellationToken cancellationToken)
    {
        var boostPeer = new TPeerChannel { ChannelId = parsed.ChannelId };
        int? giveawayPostId = launchMsgId > 0 ? launchMsgId : null;

        foreach (var winnerId in winners)
        {
            if (perUserStars <= 0)
            {
                continue;
            }

            await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, winnerId, perUserStars);
            var txId = await StarsBalanceHelper.AddTransactionAsync(
                mongoDatabase,
                winnerId,
                perUserStars,
                gift: false,
                peerChannelId: parsed.ChannelId,
                title: null,
                giveawayPostId: giveawayPostId);
            await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, winnerId);

            var prizeAction = new TMessageActionPrizeStars
            {
                Unclaimed = false,
                Stars = perUserStars,
                TransactionId = txId,
                BoostPeer = boostPeer,
                GiveawayMsgId = launchMsgId
            };

            await SendSystemPrivateServiceMessageAsync(winnerId, prizeAction);
        }

        if (unclaimedCount > 0 && parsed.RefundOwnerUserId > 0)
        {
            var remainingStars = Math.Max(0, parsed.Stars - (long)winners.Count * perUserStars);
            if (remainingStars > 0)
            {
                await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, parsed.RefundOwnerUserId, remainingStars);
                var refundTxId = await StarsBalanceHelper.AddTransactionAsync(
                    mongoDatabase,
                    parsed.RefundOwnerUserId,
                    remainingStars,
                    gift: false,
                    refund: true,
                    peerChannelId: parsed.ChannelId,
                    title: null,
                    giveawayPostId: giveawayPostId);
                await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, parsed.RefundOwnerUserId);

                var refundAction = new TMessageActionPrizeStars
                {
                    Unclaimed = true,
                    Stars = remainingStars,
                    TransactionId = refundTxId,
                    BoostPeer = boostPeer,
                    GiveawayMsgId = launchMsgId
                };

                await SendSystemPrivateServiceMessageAsync(parsed.RefundOwnerUserId, refundAction);
            }
        }

        var yearlyBoosts = parsed.Boosts > 0
            ? parsed.Boosts
            : StarsCatalog.FindGiveaway(parsed.Stars)?.YearlyBoosts ?? Math.Max(1, (int)(parsed.Stars / 500));
        var boostExpiresAt = (parsed.StartDate > 0 ? parsed.StartDate : now) + 365 * 86400;
        await boostService.RecordStarsGiveawayBoostAsync(
            parsed.GiveawayKey,
            parsed.ChannelId,
            launchMsgId,
            yearlyBoosts,
            boostExpiresAt,
            parsed.Stars,
            cancellationToken);
    }

    private async Task DistributePremiumPrizesAsync(
        ParsedGiveawayDocument parsed,
        int launchMsgId,
        List<long> winners,
        int unclaimedCount,
        int now,
        CancellationToken cancellationToken)
    {
        var months = Math.Max(1, parsed.Months);
        var days = PremiumDuration.DaysFromMonths(months);
        var codeCol = mongoDatabase.GetCollection<BsonDocument>(GiveawayDocumentReader.GiftCodesCollectionName);
        var boostPeer = new TPeerChannel { ChannelId = parsed.ChannelId };
        var boostResults = new List<(long WinnerUserId, string? GiftSlug, bool Unclaimed)>(winners.Count + unclaimedCount);

        foreach (var winnerId in winners)
        {
            var slug = GiveawayDocumentReader.GenerateGiftSlug();
            await codeCol.InsertOneAsync(new BsonDocument
            {
                ["_id"] = slug,
                ["Slug"] = slug,
                ["ChannelId"] = parsed.ChannelId,
                ["FromUserId"] = parsed.RefundOwnerUserId,
                ["ToId"] = winnerId,
                ["ViaGiveaway"] = true,
                ["Unclaimed"] = false,
                ["GiveawayMsgId"] = launchMsgId,
                ["Months"] = months,
                ["Days"] = days,
                ["Date"] = now,
                ["Used"] = false,
                ["UsedDate"] = BsonNull.Value,
                ["UsedBy"] = BsonNull.Value
            }, cancellationToken: cancellationToken);

            var giftCodeAction = new TMessageActionGiftCode
            {
                ViaGiveaway = true,
                Unclaimed = false,
                BoostPeer = boostPeer,
                Days = days,
                Slug = slug
            };

            await SendSystemPrivateServiceMessageAsync(winnerId, giftCodeAction);
            boostResults.Add((winnerId, slug, false));
        }

        for (var i = 0; i < unclaimedCount; i++)
        {
            var unclaimedSlug = GiveawayDocumentReader.GenerateGiftSlug();
            await codeCol.InsertOneAsync(new BsonDocument
            {
                ["_id"] = unclaimedSlug,
                ["Slug"] = unclaimedSlug,
                ["ChannelId"] = parsed.ChannelId,
                ["FromUserId"] = parsed.RefundOwnerUserId,
                ["ToId"] = BsonNull.Value,
                ["ViaGiveaway"] = true,
                ["Unclaimed"] = true,
                ["GiveawayMsgId"] = launchMsgId,
                ["Months"] = months,
                ["Days"] = days,
                ["Date"] = now,
                ["Used"] = false,
                ["UsedDate"] = BsonNull.Value,
                ["UsedBy"] = BsonNull.Value
            }, cancellationToken: cancellationToken);

            if (parsed.RefundOwnerUserId > 0)
            {
                var unclaimedAction = new TMessageActionGiftCode
                {
                    ViaGiveaway = true,
                    Unclaimed = true,
                    BoostPeer = boostPeer,
                    Days = days,
                    Slug = unclaimedSlug
                };
                await SendSystemPrivateServiceMessageAsync(parsed.RefundOwnerUserId, unclaimedAction);
            }

            boostResults.Add((0L, unclaimedSlug, true));
        }

        var perPremiumBoosts = appConfigHelper.GetInt32Value("giveaway_boosts_per_premium", 4);
        var boostExpiresAt = (parsed.StartDate > 0 ? parsed.StartDate : now) + days * 86400;
        await boostService.FinalizeGiveawayBoostsAsync(
            parsed.GiveawayKey,
            parsed.ChannelId,
            launchMsgId,
            boostResults,
            Math.Max(1, perPremiumBoosts),
            boostExpiresAt,
            stars: null,
            creatorUserId: parsed.RefundOwnerUserId,
            cancellationToken: cancellationToken);
    }

    private async Task<int> PublishGiveawayResultsMessageAsync(
        ParsedGiveawayDocument parsed,
        IChannelReadModel? mainChannel,
        int launchMsgId,
        List<long> winners,
        int unclaimedCount,
        int now)
    {
        var resultsMsgId = await idGenerator.NextIdAsync(IdType.MessageId, parsed.ChannelId);
        var channelPeer = new Peer(PeerType.Channel, parsed.ChannelId);
        var sendAs = mainChannel?.Broadcast == true ? null : parsed.ChannelId.ToChannelPeer();
        var reqInfo = RequestInfo.Empty with { RequestId = Guid.NewGuid(), UserId = NotificationServiceUserId };

        if (parsed.WinnersAreVisible && winners.Count > 0)
        {
            var resultsMedia = new TMessageMediaGiveawayResults
            {
                OnlyNewSubscribers = parsed.OnlyNewSubscribers,
                Refunded = false,
                ChannelId = parsed.ChannelId,
                AdditionalPeersCount = parsed.AdditionalChannels.Count > 0 ? parsed.AdditionalChannels.Count : null,
                LaunchMsgId = launchMsgId > 0 ? launchMsgId : 1,
                WinnersCount = winners.Count,
                UnclaimedCount = unclaimedCount,
                Winners = new TVector<long>(winners.Take(MaxPublicWinnersInResultsMedia)),
                Months = parsed.IsStars ? null : Math.Max(1, parsed.Months),
                Stars = parsed.IsStars ? parsed.Stars : null,
                PrizeDescription = parsed.PrizeDescription,
                UntilDate = now
            };

            var sendInput = new SendMessageInput(
                reqInfo,
                NotificationServiceUserId,
                channelPeer,
                string.Empty,
                Random.Shared.NextInt64(),
                sendMessageType: SendMessageType.Media,
                messageType: MessageType.Text,
                media: resultsMedia,
                sendAs: sendAs,
                messageId: resultsMsgId);

            await messageAppService.SendMessageAsync([sendInput]);
        }
        else
        {
            var resultsAction = new TMessageActionGiveawayResults
            {
                Stars = parsed.IsStars,
                WinnersCount = winners.Count,
                UnclaimedCount = unclaimedCount
            };

            var replyTo = launchMsgId > 0
                ? new TInputReplyToMessage { ReplyToMsgId = launchMsgId }
                : null;

            var sendInput = new SendMessageInput(
                reqInfo,
                NotificationServiceUserId,
                channelPeer,
                string.Empty,
                Random.Shared.NextInt64(),
                sendMessageType: SendMessageType.MessageService,
                messageType: MessageType.Text,
                messageAction: resultsAction,
                inputReplyTo: replyTo,
                sendAs: sendAs,
                messageId: resultsMsgId);

            await messageAppService.SendMessageAsync([sendInput]);
        }

        return resultsMsgId;
    }

    private Task SendSystemPrivateServiceMessageAsync(long recipientUserId, IMessageAction action)
    {
        var sendInput = new SendMessageInput(
            RequestInfo.Empty with { RequestId = Guid.NewGuid(), UserId = NotificationServiceUserId },
            NotificationServiceUserId,
            new Peer(PeerType.User, recipientUserId),
            string.Empty,
            Random.Shared.NextInt64(),
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: action);

        return messageAppService.SendMessageAsync([sendInput]);
    }
}
