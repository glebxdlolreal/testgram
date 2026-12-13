using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Giveaways;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;
/// <summary>
/// Obtain information about a <a href="https://corefork.telegram.org/api/giveaways">Telegram Premium or Star giveaway »</a>.
/// Possible errors
/// Code Type Description
/// 400 MESSAGE_ID_INVALID The provided message id is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 406 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getGiveawayInfo"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetGiveawayInfoHandler(
    IMongoDatabase database,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IQueryProcessor queryProcessor,
    IChannelAppService channelAppService,
    IUserAppService userAppService,
    ICountryHelper countryHelper,
    IBoostService boostService)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetGiveawayInfo, MyTelegram.Schema.Payments.IGiveawayInfo>
{
    protected override async Task<MyTelegram.Schema.Payments.IGiveawayInfo> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetGiveawayInfo obj)
    {
        if (obj.MsgId <= 0)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        await accessHashHelper2.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var memberCol = database.GetCollection<BsonDocument>("eventflow-channelmemberreadmodel");

        // Enforce private channel access when querying a channel peer directly.
        if (peer!.PeerType == PeerType.Channel)
        {
            var reqChannel = await channelAppService.GetAsync((long?)peer.PeerId);
            if (reqChannel == null || reqChannel.IsDeleted)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }

            if (string.IsNullOrEmpty(reqChannel!.UserName))
            {
                var isParticipant = reqChannel.CreatorId == input.UserId
                    || reqChannel.AdminList.Any(a => a.UserId == input.UserId)
                    || await IsActiveMemberAsync(memberCol, peer.PeerId, input.UserId);
                if (!isParticipant)
                {
                    RpcErrors.RpcErrors406.ChannelPrivate.ThrowRpcError();
                }
            }
        }

        // Resolve the canonical (channelId, launchMsgId) from the message so forwarded giveaway posts
        // in private chats, groups, or other channels work seamlessly alongside direct channel messages.
        var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;
        var messageReadModel = await queryProcessor.ProcessAsync(
            new GetMessageByIdQuery(MessageId.Create(ownerPeerId, obj.MsgId).Value));

        long giveawayChannelId = 0;
        int giveawayLaunchMsgId = 0;

        if (messageReadModel != null)
        {
            switch (messageReadModel.Media2)
            {
                case TMessageMediaGiveaway mediaGiveaway:
                    giveawayChannelId = mediaGiveaway.Channels is { Count: > 0 }
                        ? mediaGiveaway.Channels[0]
                        : (peer.PeerType == PeerType.Channel ? peer.PeerId : 0);
                    giveawayLaunchMsgId = messageReadModel.FwdHeader?.ChannelPost is > 0
                        ? messageReadModel.FwdHeader.ChannelPost.Value
                        : (peer.PeerType == PeerType.Channel && peer.PeerId == giveawayChannelId ? obj.MsgId : 0);
                    break;

                case TMessageMediaGiveawayResults mediaResults:
                    giveawayChannelId = mediaResults.ChannelId;
                    giveawayLaunchMsgId = mediaResults.LaunchMsgId;
                    break;

                default:
                    if (messageReadModel.MessageAction is TMessageActionGiveawayResults &&
                        messageReadModel.ReplyToMsgId is > 0 &&
                        peer.PeerType == PeerType.Channel)
                    {
                        giveawayChannelId = peer.PeerId;
                        giveawayLaunchMsgId = messageReadModel.ReplyToMsgId.Value;
                    }
                    else
                    {
                        RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
                    }
                    break;
            }
        }
        else if (peer.PeerType == PeerType.Channel)
        {
            giveawayChannelId = peer.PeerId;
            giveawayLaunchMsgId = obj.MsgId;
        }
        else
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        if (giveawayChannelId <= 0)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var giveawayDoc = await FindGiveawayDocumentAsync(
            giveawayChannelId,
            giveawayLaunchMsgId,
            messageReadModel?.Media2 as TMessageMediaGiveaway,
            messageReadModel?.Date ?? 0);
        if (giveawayDoc == null)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var parsed = GiveawayDocumentReader.Parse(giveawayDoc!);
        var userId = input.UserId;
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        if (string.Equals(parsed.Status, "finished", StringComparison.OrdinalIgnoreCase) || parsed.Refunded)
        {
            var isWinner = parsed.WinnersList.Contains(userId);
            string? slug = null;
            long? starsPrize = null;

            if (isWinner)
            {
                if (parsed.IsStars)
                {
                    starsPrize = parsed.PerUserStars > 0 ? parsed.PerUserStars : null;
                }
                else
                {
                    var codeCol = database.GetCollection<BsonDocument>(GiveawayDocumentReader.GiftCodesCollectionName);
                    var codeFilter = Builders<BsonDocument>.Filter.And(
                        Builders<BsonDocument>.Filter.Eq("ChannelId", parsed.ChannelId),
                        Builders<BsonDocument>.Filter.Eq("GiveawayMsgId", parsed.MsgId),
                        Builders<BsonDocument>.Filter.Eq("ToId", userId));
                    var code = await codeCol.Find(codeFilter).FirstOrDefaultAsync();
                    slug = code != null ? GiveawayDocumentReader.GetNullableNonEmptyString(code, "Slug") : null;
                }
            }

            var winnersCount = parsed.WinnersList.Count;
            int? activatedCount = null;
            if (!parsed.IsStars)
            {
                var codeCol = database.GetCollection<BsonDocument>(GiveawayDocumentReader.GiftCodesCollectionName);
                var usedCount = (int)await codeCol.CountDocumentsAsync(
                    Builders<BsonDocument>.Filter.And(
                        Builders<BsonDocument>.Filter.Eq("ChannelId", parsed.ChannelId),
                        Builders<BsonDocument>.Filter.Eq("GiveawayMsgId", parsed.MsgId),
                        Builders<BsonDocument>.Filter.Eq("Used", true),
                        Builders<BsonDocument>.Filter.Ne("Unclaimed", true)));
                // TDLib logs an error if activated_count > winners_count.
                activatedCount = Math.Clamp(usedCount, 0, winnersCount);
            }

            return new TGiveawayInfoResults
            {
                Winner = isWinner,
                Refunded = parsed.Refunded,
                StartDate = parsed.StartDate,
                FinishDate = parsed.FinishedAt > 0 ? parsed.FinishedAt : parsed.UntilDate,
                WinnersCount = winnersCount,
                GiftCodeSlug = slug,
                StarsPrize = starsPrize,
                ActivatedCount = activatedCount
            };
        }

        // Ongoing (or preparing results) giveaway: load all required channels and caller memberships in batches.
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

        // 1. Admin disqualification takes precedence across main and all additional channels.
        long? adminDisallowedChatId = null;
        foreach (var cid in allChannelIds)
        {
            if (channelsById.TryGetValue(cid, out var ch) &&
                (ch.CreatorId == userId || ch.AdminList.Any(a => a.UserId == userId)))
            {
                adminDisallowedChatId = cid;
                break;
            }
        }

        // 2. Country disqualification (resolved from user's phone number).
        string? disallowedCountry = null;
        if (adminDisallowedChatId == null && parsed.CountriesIso2.Count > 0)
        {
            var user = await userAppService.GetAsync(userId);
            var userIso2 = GiveawayDocumentReader.ResolveCountryIso2(countryHelper, user?.PhoneNumber);
            if (string.IsNullOrEmpty(userIso2) ||
                !parsed.CountriesIso2.Contains(userIso2, StringComparer.OrdinalIgnoreCase))
            {
                disallowedCountry = userIso2 ?? "ZZ";
            }
        }

        // Load caller's active (not left, not kicked) memberships across all required channels in one query.
        var activeMemberFilter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.In("ChannelId", allChannelIds),
            Builders<BsonDocument>.Filter.Eq("UserId", userId),
            Builders<BsonDocument>.Filter.Ne("Left", true),
            Builders<BsonDocument>.Filter.Ne("Kicked", true));
        var memberDocs = await memberCol.Find(activeMemberFilter).ToListAsync();
        var membersByChannel = memberDocs
            .GroupBy(d => GiveawayDocumentReader.GetInt64(d, "ChannelId"))
            .ToDictionary(g => g.Key, g => g.First());

        // 3. Joined-too-early disqualification when only_new_subscribers is enabled.
        int? joinedTooEarlyDate = null;
        if (adminDisallowedChatId == null && disallowedCountry == null && parsed.OnlyNewSubscribers)
        {
            foreach (var cid in allChannelIds)
            {
                if (membersByChannel.TryGetValue(cid, out var memberDoc))
                {
                    // ChannelMemberReadModel stores the join unix timestamp in "Date" (not "JoinDate").
                    var joinDate = GiveawayDocumentReader.GetTimestamp(memberDoc, "Date");
                    if (joinDate == 0)
                    {
                        joinDate = GiveawayDocumentReader.GetTimestamp(memberDoc, "JoinDate");
                    }

                    if (joinDate > 0 && joinDate < parsed.StartDate)
                    {
                        joinedTooEarlyDate = joinedTooEarlyDate.HasValue
                            ? Math.Min(joinedTooEarlyDate.Value, joinDate)
                            : joinDate;
                    }
                }
            }
        }

        var subscribedToAll = allChannelIds.All(membersByChannel.ContainsKey);
        var participating = subscribedToAll
            && adminDisallowedChatId == null
            && disallowedCountry == null
            && joinedTooEarlyDate == null;
        var preparingResults = string.Equals(parsed.Status, "completing", StringComparison.OrdinalIgnoreCase)
            || parsed.Status is "distributing" or "review"
            || (string.Equals(parsed.Status, "active", StringComparison.OrdinalIgnoreCase)
                && parsed.UntilDate > 0
                && parsed.UntilDate <= now);

        return new TGiveawayInfo
        {
            Participating = participating,
            PreparingResults = preparingResults,
            StartDate = parsed.StartDate,
            JoinedTooEarlyDate = joinedTooEarlyDate,
            AdminDisallowedChatId = adminDisallowedChatId,
            DisallowedCountry = disallowedCountry
        };
    }

    private async Task<BsonDocument?> FindGiveawayDocumentAsync(
        long channelId,
        int launchMsgId,
        TMessageMediaGiveaway? mediaGiveaway = null,
        int messageDate = 0)
    {
        var collection = database.GetCollection<BsonDocument>(GiveawayDocumentReader.GiveawaysCollectionName);
        var fb = Builders<BsonDocument>.Filter;

        if (launchMsgId > 0)
        {
            var byMsgId = await collection.Find(
                fb.And(
                    fb.Eq("ChannelId", channelId),
                    fb.Or(
                        fb.Eq("MsgId", launchMsgId),
                        fb.Eq("ResultsMsgId", launchMsgId)))).FirstOrDefaultAsync();
            if (byMsgId != null)
            {
                return byMsgId;
            }

            // Legacy fallback 1: MsgId was 0 on older rows; resolve RandomId from raw message document.
            var msgCol = database.GetCollection<BsonDocument>("eventflow-messagereadmodel");
            var msgDoc = await msgCol.Find(
                fb.And(
                    fb.Eq("OwnerPeerId", channelId),
                    fb.Eq("MessageId", launchMsgId))).FirstOrDefaultAsync();
            var fallbackRandomId = msgDoc != null ? GiveawayDocumentReader.GetInt64(msgDoc, "RandomId") : 0L;
            if (fallbackRandomId != 0)
            {
                var byRandomId = await collection.Find(
                    fb.And(
                        fb.Eq("ChannelId", channelId),
                        fb.Or(
                            fb.Eq("MessageRandomId", fallbackRandomId),
                            fb.Eq("RandomId", fallbackRandomId)))).FirstOrDefaultAsync();
                if (byRandomId != null)
                {
                    await BackfillLegacyGiveawayMsgIdAsync(collection, byRandomId, launchMsgId);
                    return byRandomId;
                }
            }

            // Legacy fallback 2: older message read models do not store RandomId; match unlinked
            // giveaway rows (MsgId <= 0) by channel, UntilDate, StartDate, and prize shape.
            if (mediaGiveaway is { UntilDate: > 0 })
            {
                var candidates = await collection.Find(
                    fb.And(
                        fb.Eq("ChannelId", channelId),
                        fb.Lte("MsgId", 0),
                        fb.Eq("UntilDate", mediaGiveaway.UntilDate))).ToListAsync();

                var matched = MatchLegacyGiveawayCandidate(candidates, mediaGiveaway, messageDate);
                if (matched != null)
                {
                    await BackfillLegacyGiveawayMsgIdAsync(collection, matched, launchMsgId);
                    return matched;
                }
            }
        }

        return null;
    }

    private async Task BackfillLegacyGiveawayMsgIdAsync(
        IMongoCollection<BsonDocument> collection,
        BsonDocument giveawayDoc,
        int launchMsgId)
    {
        if (GiveawayDocumentReader.GetInt32(giveawayDoc, "MsgId") > 0)
        {
            return;
        }

        await collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", giveawayDoc["_id"]),
            Builders<BsonDocument>.Update.Set("MsgId", launchMsgId));
        giveawayDoc["MsgId"] = launchMsgId;
        var key = giveawayDoc["_id"].ToString() ?? string.Empty;
        await boostService.UpdateGiveawayBoostMessageIdAsync(key, launchMsgId);
    }

    private static BsonDocument? MatchLegacyGiveawayCandidate(
        List<BsonDocument> candidates,
        TMessageMediaGiveaway mediaGiveaway,
        int messageDate)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        var filtered = candidates.Where(doc =>
        {
            var winners = GiveawayDocumentReader.GetInt32(doc, "Winners");
            if (winners > 0 && winners != mediaGiveaway.Quantity)
            {
                return false;
            }

            if (mediaGiveaway.Stars is > 0)
            {
                return GiveawayDocumentReader.GetInt64(doc, "Stars") == mediaGiveaway.Stars.Value;
            }

            if (mediaGiveaway.Months is > 0)
            {
                return GiveawayDocumentReader.GetInt32(doc, "Months") == mediaGiveaway.Months.Value;
            }

            return true;
        }).ToList();

        if (filtered.Count == 0)
        {
            return null;
        }

        if (messageDate > 0)
        {
            var exactDate = filtered.FirstOrDefault(doc => GiveawayDocumentReader.GetInt32(doc, "StartDate") == messageDate);
            if (exactDate != null)
            {
                return exactDate;
            }

            var closest = filtered
                .Select(doc => (Doc: doc, Delta: Math.Abs(GiveawayDocumentReader.GetInt32(doc, "StartDate") - messageDate)))
                .OrderBy(x => x.Delta)
                .First();
            if (closest.Delta <= 60)
            {
                return closest.Doc;
            }
        }

        return filtered.Count == 1 ? filtered[0] : null;
    }

    private static Task<bool> IsActiveMemberAsync(IMongoCollection<BsonDocument> memberCol, long channelId, long userId) =>
        memberCol.Find(
            Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("ChannelId", channelId),
                Builders<BsonDocument>.Filter.Eq("UserId", userId),
                Builders<BsonDocument>.Filter.Ne("Left", true),
                Builders<BsonDocument>.Filter.Ne("Kicked", true))).AnyAsync();
}