using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Giveaways;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.Premium;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;
/// <summary>
/// Launch a <a href="https://corefork.telegram.org/api/giveaways">prepaid giveaway »</a>.
/// Possible errors
/// Code Type Description
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 UNTIL_DATE_INVALID The specified until_date is invalid.
/// 400 PURPOSE_INVALID The specified payment purpose is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.launchPrepaidGiveaway"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class LaunchPrepaidGiveawayHandler(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IPremiumPurchaseGate premiumPurchaseGate,
    IStarsPurchaseGate starsPurchaseGate,
    IGiveawayValidator giveawayValidator,
    IGiveawayService giveawayService)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestLaunchPrepaidGiveaway, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Payments.RequestLaunchPrepaidGiveaway obj)
    {
        await accessHashHelper2.CheckAccessHashAsync(input, obj.Peer);
        var targetPeer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (targetPeer == null || targetPeer.PeerType != PeerType.Channel)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        // Verify caller is an admin with giveaway launch rights on obj.Peer.
        await giveawayValidator.ValidateBoostChannelAdminAsync(input, obj.Peer, throwChatAdminRequired: true);

        var giveawayCol = mongoDatabase.GetCollection<BsonDocument>(GiveawayDocumentReader.GiveawaysCollectionName);
        var prepaidFilter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("GiveawayId", obj.GiveawayId),
            Builders<BsonDocument>.Filter.Eq("ChannelId", targetPeer!.PeerId),
            Builders<BsonDocument>.Filter.Eq("Status", "prepaid"));

        // Peek before claiming so validation failures do not consume or lock the prepaid giveaway.
        var previewDoc = await giveawayCol.Find(prepaidFilter).FirstOrDefaultAsync();
        if (previewDoc == null)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var parsed = GiveawayDocumentReader.Parse(previewDoc!);
        var isStars = parsed.IsStars;
        var winners = Math.Max(1, parsed.Winners);

        ValidatedPremiumGiveaway? validatedPremium = null;
        ValidatedStarsGiveaway? validatedStars = null;

        if (isStars)
        {
            if (obj.Purpose is not TInputStorePaymentStarsGiveaway starsPurpose)
            {
                RpcErrors.RpcErrors400.PurposeInvalid.ThrowRpcError();
                return null!;
            }

            await starsPurchaseGate.EnsureAllowedAsync(input.UserId);

            // Purpose.BoostPeer must match obj.Peer, and prepaid prize parameters come from the prepaid row.
            var normalizedStarsPurpose = new TInputStorePaymentStarsGiveaway
            {
                OnlyNewSubscribers = starsPurpose.OnlyNewSubscribers,
                WinnersAreVisible = starsPurpose.WinnersAreVisible,
                Stars = parsed.Stars > 0 ? parsed.Stars : starsPurpose.Stars,
                BoostPeer = starsPurpose.BoostPeer,
                AdditionalPeers = starsPurpose.AdditionalPeers,
                CountriesIso2 = starsPurpose.CountriesIso2,
                PrizeDescription = starsPurpose.PrizeDescription,
                RandomId = starsPurpose.RandomId,
                UntilDate = starsPurpose.UntilDate,
                Currency = starsPurpose.Currency,
                Amount = starsPurpose.Amount,
                Users = winners
            };

            validatedStars = await giveawayValidator.ValidateStarsGiveawayAsync(
                input,
                normalizedStarsPurpose,
                requireCatalogOption: false,
                throwChatAdminRequired: true);

            if (validatedStars.BoostChannel.ChannelId != targetPeer.PeerId)
            {
                RpcErrors.RpcErrors400.BoostPeerInvalid.ThrowRpcError();
            }

            if (parsed.Boosts > 0 && validatedStars.YearlyBoosts != parsed.Boosts)
            {
                validatedStars = validatedStars with { YearlyBoosts = parsed.Boosts };
            }
        }
        else
        {
            if (obj.Purpose is not TInputStorePaymentPremiumGiveaway premiumPurpose)
            {
                RpcErrors.RpcErrors400.PurposeInvalid.ThrowRpcError();
                return null!;
            }

            // Handing out Premium is still selling it: off for an account Premium is blocked for.
            await premiumPurchaseGate.EnsureAllowedAsync(input.UserId);

            var months = parsed.Months > 0 ? parsed.Months : 12;
            validatedPremium = await giveawayValidator.ValidatePremiumGiveawayAsync(
                input,
                premiumPurpose,
                winners: winners,
                months: months,
                requireCatalogOption: false,
                throwChatAdminRequired: true);

            if (validatedPremium.BoostChannel.ChannelId != targetPeer.PeerId)
            {
                RpcErrors.RpcErrors400.BoostPeerInvalid.ThrowRpcError();
            }
        }

        // Atomically claim the prepaid row so concurrent launchPrepaidGiveaway calls cannot double-launch.
        var claimed = await giveawayCol.FindOneAndUpdateAsync(
            Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("_id", parsed.RawId),
                Builders<BsonDocument>.Filter.Eq("Status", "prepaid")),
            Builders<BsonDocument>.Update.Set("Status", "launching"),
            new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After });

        if (claimed == null)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        try
        {
            if (isStars)
            {
                await giveawayService.LaunchStarsGiveawayAsync(
                    input,
                    validatedStars!,
                    prepaidDocumentId: parsed.RawId,
                    prepaidGiveawayId: parsed.GiveawayId,
                    prepaidPurchasedBy: parsed.PurchasedBy > 0 ? parsed.PurchasedBy : null);
            }
            else
            {
                await giveawayService.LaunchPremiumGiveawayAsync(
                    input,
                    validatedPremium!,
                    prepaidDocumentId: parsed.RawId,
                    prepaidGiveawayId: parsed.GiveawayId,
                    prepaidPurchasedBy: parsed.PurchasedBy > 0 ? parsed.PurchasedBy : null);
            }
        }
        catch
        {
            // Roll back status to "prepaid" if launching failed before activation.
            await giveawayCol.UpdateOneAsync(
                Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Eq("_id", parsed.RawId),
                    Builders<BsonDocument>.Filter.Eq("Status", "launching")),
                Builders<BsonDocument>.Update.Set("Status", "prepaid"));
            throw;
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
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