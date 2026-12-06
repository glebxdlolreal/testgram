using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Extensions;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;
/// <summary>
/// Launch a <a href="https://corefork.telegram.org/api/giveaways">prepaid giveaway »</a>.
/// Possible errors
/// Code Type Description
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.launchPrepaidGiveaway"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class LaunchPrepaidGiveawayHandler(
    IMongoDatabase mongoDatabase,
    IMessageAppService messageAppService,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IQueryProcessor queryProcessor,
    IPremiumPurchaseGate premiumPurchaseGate,
    IBoostService boostService,
    IAppConfigHelper appConfigHelper)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestLaunchPrepaidGiveaway, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Payments.RequestLaunchPrepaidGiveaway obj)
    {
        // Validate peer
        await accessHashHelper2.CheckAccessHashAsync(input, obj.Peer);
        var targetPeer = peerHelper.GetPeer(obj.Peer, input.UserId);

        if (targetPeer.PeerType != PeerType.Channel)
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();

        // Get prepaid giveaway from MongoDB
        var giveawayCol = mongoDatabase.GetCollection<BsonDocument>("giveaways");
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("GiveawayId", obj.GiveawayId),
            Builders<BsonDocument>.Filter.Eq("Status", "prepaid")
        );
        var giveaway = await giveawayCol.Find(filter).FirstOrDefaultAsync();

        if (giveaway == null)
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();

        // Prepaid for one channel, and launched there by one of its admins only.
        if (giveaway!.TryGetValue("ChannelId", out var prepaidChannelId) && prepaidChannelId.ToInt64() != targetPeer.PeerId)
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();

        var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(targetPeer.PeerId));
        if (channel == null ||
            (channel.CreatorId != input.UserId && channel.AdminList.All(admin => admin.UserId != input.UserId)))
            RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();

        // Extract giveaway data
        var type = giveaway["Type"].AsString; // "premium" or "stars"
        var winners = giveaway["Winners"].AsInt32;
        var untilDate = giveaway["UntilDate"].AsInt32;
        var onlyNewSubscribers = giveaway.Contains("OnlyNewSubscribers") && giveaway["OnlyNewSubscribers"].AsBoolean;
        var winnersAreVisible = giveaway.Contains("WinnersAreVisible") && giveaway["WinnersAreVisible"].AsBoolean;

        // Update purpose with actual data from request
        long? stars = null;
        int? months = null;
        int untilDateFromPurpose = untilDate; // Default from prepaid giveaway
        string? prizeDescription = null;
        var additionalChannels = new List<long>();
        var countries = new List<string>();

        if (obj.Purpose is TInputStorePaymentPremiumGiveaway premiumPurpose)
        {
            // Handing out Premium is still selling it: off for an account Premium is blocked for.
            await premiumPurchaseGate.EnsureAllowedAsync(input.UserId);
            months = giveaway.Contains("Months") ? giveaway["Months"].AsInt32 : 12;
            prizeDescription = premiumPurpose.PrizeDescription;
            untilDateFromPurpose = premiumPurpose.UntilDate; // Use date from purpose

            if (premiumPurpose.AdditionalPeers != null)
            {
                foreach (var peer in premiumPurpose.AdditionalPeers)
                {
                    var p = peerHelper.GetPeer(peer, input.UserId);
                    if (p.PeerType == PeerType.Channel)
                        additionalChannels.Add(p.PeerId);
                }
            }

            if (premiumPurpose.CountriesIso2 != null)
                countries.AddRange(premiumPurpose.CountriesIso2);
        }
        else if (obj.Purpose is TInputStorePaymentStarsGiveaway starsPurpose)
        {
            stars = giveaway.Contains("Stars") ? giveaway["Stars"].AsInt64 : starsPurpose.Stars;
            prizeDescription = starsPurpose.PrizeDescription;
            untilDateFromPurpose = starsPurpose.UntilDate; // Use date from purpose

            if (starsPurpose.AdditionalPeers != null)
            {
                foreach (var peer in starsPurpose.AdditionalPeers)
                {
                    var p = peerHelper.GetPeer(peer, input.UserId);
                    if (p.PeerType == PeerType.Channel)
                        additionalChannels.Add(p.PeerId);
                }
            }

            if (starsPurpose.CountriesIso2 != null)
                countries.AddRange(starsPurpose.CountriesIso2);
        }

        // Create messageMediaGiveaway
        IMessageMedia media;
        if (type == "stars")
        {
            media = new TMessageMediaGiveaway
            {
                OnlyNewSubscribers = onlyNewSubscribers,
                WinnersAreVisible = winnersAreVisible,
                Channels = new TVector<long> { targetPeer.PeerId },
                CountriesIso2 = countries.Count > 0 ? new TVector<string>(countries) : null,
                PrizeDescription = prizeDescription,
                UntilDate = untilDateFromPurpose,
                Quantity = winners,
                Stars = stars ?? 0
            };
        }
        else
        {
            media = new TMessageMediaGiveaway
            {
                OnlyNewSubscribers = onlyNewSubscribers,
                WinnersAreVisible = winnersAreVisible,
                Channels = new TVector<long> { targetPeer.PeerId },
                CountriesIso2 = countries.Count > 0 ? new TVector<string>(countries) : null,
                PrizeDescription = prizeDescription,
                UntilDate = untilDateFromPurpose,
                Quantity = winners,
                Months = months ?? 12
            };
        }

        // Send giveaway message to channel
        var messageRandomId = Random.Shared.NextInt64();
        var sendInput = new SendMessageInput(
            input.ToRequestInfo() with { ReqMsgId = 0 },
            input.UserId,
            targetPeer,
            string.Empty,
            messageRandomId,
            sendMessageType: SendMessageType.Media,
            messageType: MessageType.Text,
            media: media
        );

        await messageAppService.SendMessageAsync([sendInput]);

        // Update giveaway status in MongoDB
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var update = Builders<BsonDocument>.Update
            .Set("Status", "active")
            .Set("ChannelId", targetPeer.PeerId)
            .Set("UntilDate", untilDateFromPurpose)
            .Set("StartDate", now)
            .Set("CreatedBy", input.UserId)
            .Set("MessageRandomId", messageRandomId)
            .Set("AdditionalChannels", new BsonArray(additionalChannels))
            .Set("Countries", new BsonArray(countries))
            .Set("PrizeDescription", prizeDescription ?? string.Empty)
            .Set("LaunchedAt", DateTime.UtcNow);

        await giveawayCol.UpdateOneAsync(filter, update);

        // Grant giveaway boosts to the channel immediately on launch.
        var giveawayKey = giveaway["_id"].IsString ? giveaway["_id"].AsString : giveaway["_id"].ToString()!;
        var msgId = giveaway.Contains("MsgId") ? BoostDocumentReader.GetInt32(giveaway, "MsgId") : 0;
        if (type == "stars")
        {
            var starsTotal = stars ?? 0;
            var yearlyBoosts = giveaway.Contains("Boosts") && BoostDocumentReader.GetInt32(giveaway, "Boosts") > 0
                ? BoostDocumentReader.GetInt32(giveaway, "Boosts")
                : StarsCatalog.FindGiveaway(starsTotal)?.YearlyBoosts ?? Math.Max(1, (int)(starsTotal / 500));
            await boostService.RecordGiveawayBoostsAsync(
                giveawayKey,
                targetPeer.PeerId,
                msgId,
                winnersCount: 1,
                multiplier: yearlyBoosts,
                expiresAt: now + 365 * 86400,
                stars: starsTotal > 0 ? starsTotal : null);
        }
        else
        {
            var boostMonths = months ?? 12;
            var perPremiumBoosts = appConfigHelper.GetInt32Value("giveaway_boosts_per_premium", 4);
            var durationSeconds = PremiumDuration.DaysFromMonths(boostMonths) * 86400;
            await boostService.RecordGiveawayBoostsAsync(
                giveawayKey,
                targetPeer.PeerId,
                msgId,
                winnersCount: Math.Max(1, winners),
                multiplier: Math.Max(1, perPremiumBoosts),
                expiresAt: now + durationSeconds);
        }

        // SendMessageAsync used ReqMsgId = 0 so the channel post arrives as an update push;
        // returning null! here used to leave the RPC hanging indefinitely.
        return new TUpdates
        {
            Updates = new TVector<IUpdate>(),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = now,
            Seq = 0
        };
    }
}