using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Schema;
using MyTelegram.Schema.Premium;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Premium;

/// <summary>
/// Gets the current <a href="https://corefork.telegram.org/api/boost">number of boosts</a> of a channel/supergroup.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/premium.getBoostsStatus"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetBoostsStatusHandler(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IChannelAppService channelAppService,
    IBoostLevelCalculator boostLevelCalculator,
    IQueryProcessor queryProcessor,
    IOptionsMonitor<MyTelegramMessengerServerOptions>? serverOptions = null)
    : RpcResultObjectHandler<RequestGetBoostsStatus, IBoostsStatus>
{
    protected override async Task<IBoostsStatus> HandleCoreAsync(IRequestInput input, RequestGetBoostsStatus obj)
    {
        await accessHashHelper2.CheckAccessHashAsync(input, obj.Peer);

        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerType != PeerType.Channel)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var channelId = peer!.PeerId;
        var channel = await channelAppService.GetAsync((long?)channelId);
        if (channel == null || channel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        }

        if (channel!.IsMonoforum)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var activeUsername = channel.Usernames?.FirstOrDefault(u => u.Active)?.Username ?? channel.UserName;
        if (string.IsNullOrEmpty(activeUsername))
        {
            var member = await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(channelId, input.UserId));
            if (member?.Kicked == true ||
                (member is not { Left: false } && !await channelAppService.IsPublicDiscussionAsync(channel)))
            {
                RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
            }
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var collection = mongoDatabase.GetCollection<BsonDocument>(BoostSlotHelper.CollectionName);
        var rawBoosts = await collection
            .Find(Builders<BsonDocument>.Filter.Eq("ChannelId", channelId))
            .ToListAsync();

        var activeBoosts = rawBoosts
            .Select(BoostDocumentReader.Parse)
            .Where(b => b.IsActive(now))
            .ToList();

        var totalBoosts = activeBoosts.Sum(b => b.Multiplier);
        var participantsCount = channel.ParticipantsCount ?? 0;
        var isMegaGroup = !channel.Broadcast;

        var level = boostLevelCalculator.CalculateLevel(totalBoosts, participantsCount, isMegaGroup);
        var currentLevelBoosts = boostLevelCalculator.GetBoostsForLevel(level, participantsCount, isMegaGroup);
        var nextLevelBoosts = boostLevelCalculator.GetNextLevelBoosts(level, participantsCount, isMegaGroup);

        // Shared flag bit 2: my_boost and my_boost_slots must always be populated together or both omitted.
        var mySlots = activeBoosts
            .Where(b => b.IsUserSlot && b.UserId == input.UserId && b.Slot > 0)
            .Select(b => b.Slot)
            .Distinct()
            .OrderBy(s => s)
            .ToList();
        var myBoost = mySlots.Count > 0;
        TVector<int>? myBoostSlots = myBoost ? new TVector<int>(mySlots) : null;

        var boostUrl = TelegramDeepLinkHelper.GetBoostLink(activeUsername, channelId, serverOptions?.CurrentValue.JoinChatDomain);

        var isAdmin = channel.CreatorId == input.UserId ||
                      channel.AdminList.Any(a => a.UserId == input.UserId);

        int? giftBoosts = null;
        IStatsPercentValue? premiumAudience = null;
        TVector<IPrepaidGiveaway>? prepaidGiveaways = null;

        if (isAdmin)
        {
            var activeGiftBoosts = activeBoosts
                .Where(b => b.IsChannelGiftOrGiveaway)
                .Sum(b => b.Multiplier);
            giftBoosts = activeGiftBoosts;

            premiumAudience = await ComputePremiumAudienceAsync(channelId);
            prepaidGiveaways = await LoadPrepaidGiveawaysAsync(channelId);
        }

        return new TBoostsStatus
        {
            MyBoost = myBoost,
            Level = level,
            Boosts = totalBoosts,
            CurrentLevelBoosts = currentLevelBoosts,
            NextLevelBoosts = nextLevelBoosts,
            GiftBoosts = giftBoosts,
            PremiumAudience = premiumAudience,
            BoostUrl = boostUrl,
            PrepaidGiveaways = prepaidGiveaways,
            MyBoostSlots = myBoostSlots
        };
    }

    private async Task<IStatsPercentValue?> ComputePremiumAudienceAsync(long channelId)
    {
        var memberCol = mongoDatabase.GetCollection<BsonDocument>("eventflow-channelmemberreadmodel");
        var activeMemberFilter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("ChannelId", channelId),
            Builders<BsonDocument>.Filter.Ne("Left", true),
            Builders<BsonDocument>.Filter.Ne("Kicked", true));

        var totalMembers = await memberCol.CountDocumentsAsync(activeMemberFilter);
        if (totalMembers <= 0)
        {
            return null;
        }

        var memberDocs = await memberCol.Find(activeMemberFilter)
            .Project(Builders<BsonDocument>.Projection.Include("UserId"))
            .Limit(10000)
            .ToListAsync();

        var userIds = memberDocs
            .Select(m => BoostDocumentReader.GetInt64(m, "UserId"))
            .Where(id => id > 0)
            .Distinct()
            .ToList();

        var premiumCount = 0;
        if (userIds.Count > 0)
        {
            var userCol = mongoDatabase.GetCollection<BsonDocument>("eventflow-userreadmodel");
            var premiumFilter = Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.In("UserId", userIds),
                Builders<BsonDocument>.Filter.Eq("Premium", true));
            premiumCount = (int)await userCol.CountDocumentsAsync(premiumFilter);
        }

        return new TStatsPercentValue
        {
            Part = premiumCount,
            Total = totalMembers
        };
    }

    private async Task<TVector<IPrepaidGiveaway>?> LoadPrepaidGiveawaysAsync(long channelId)
    {
        var giveawayCol = mongoDatabase.GetCollection<BsonDocument>("giveaways");
        var giveawayFilter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("ChannelId", channelId),
            Builders<BsonDocument>.Filter.Eq("Status", "prepaid"));
        var giveawayDocs = await giveawayCol.Find(giveawayFilter).ToListAsync();

        if (giveawayDocs.Count == 0)
        {
            return null;
        }

        var prepaidGiveaways = new TVector<IPrepaidGiveaway>();
        foreach (var doc in giveawayDocs)
        {
            var type = BoostDocumentReader.GetString(doc, "Type") ?? "premium";
            var id = BoostDocumentReader.GetInt64(doc, "GiveawayId");
            var quantity = BoostDocumentReader.GetInt32(doc, "Winners");
            var date = BoostDocumentReader.GetTimestamp(doc, "CreatedAt");

            if (string.Equals(type, "stars", StringComparison.OrdinalIgnoreCase))
            {
                prepaidGiveaways.Add(new TPrepaidStarsGiveaway
                {
                    Id = id,
                    Stars = BoostDocumentReader.GetInt64(doc, "Stars"),
                    Quantity = quantity,
                    Boosts = BoostDocumentReader.GetInt32(doc, "Boosts"),
                    Date = date
                });
            }
            else
            {
                prepaidGiveaways.Add(new TPrepaidGiveaway
                {
                    Id = id,
                    Months = BoostDocumentReader.GetInt32(doc, "Months", 12),
                    Quantity = quantity,
                    Date = date
                });
            }
        }

        return prepaidGiveaways;
    }
}
