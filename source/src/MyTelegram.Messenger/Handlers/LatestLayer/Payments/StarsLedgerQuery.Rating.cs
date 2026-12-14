using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

internal static partial class StarsLedgerQuery
{
    internal static async Task<long> RatingAsync(IMongoDatabase database, long userId)
    {
        static BsonDocument Positive() => new("$gt", 0);
        static BsonDocument NotTrue() => new("$ne", true);
        static BsonDocument WeightedSum(BsonValue amount, int percent) => new("$group", new BsonDocument
        {
            { "_id", BsonNull.Value },
            { "points", new BsonDocument("$sum", new BsonDocument("$multiply", new BsonArray
                { new BsonDocument("$toDecimal", amount), percent })) }
        });

        static BsonDocument Include(string collection, BsonDocument filter, BsonValue amount, int percent) =>
            new("$unionWith", new BsonDocument
            {
                { "coll", collection },
                { "pipeline", new BsonArray { new BsonDocument("$match", filter), WeightedSum(amount, percent) } }
            });

        BsonDocument Transactions(bool refund, bool incoming = false) => new()
        {
            { "UserId", userId }, { "Failed", NotTrue() }, { "Pending", NotTrue() },
            { "Refund", refund ? BsonBoolean.True : NotTrue() }, { "RefundedAt", BsonNull.Value },
            { "Amount", incoming ? Positive() : new BsonDocument("$lt", 0) }
        };

        var purchases = Transactions(false);
        purchases.AddRange(new BsonDocument
        {
            { "Gift", true }, { "StargiftSlug", BsonNull.Value }, { "PremiumGiftMonths", BsonNull.Value },
            { "Offer", NotTrue() }, { "StargiftResale", NotTrue() }, { "StargiftAuctionBid", NotTrue() },
            { "StargiftUpgrade", NotTrue() }, { "StargiftPrepaidUpgrade", NotTrue() },
            { "StargiftDropOriginalDetails", NotTrue() },
            { "$or", new BsonArray { new BsonDocument("PeerUserId", Positive()), new BsonDocument("PeerChannelId", Positive()) } }
        });
        var secondary = Transactions(false);
        secondary.Add("$or", new BsonArray { new BsonDocument("StargiftResale", true), new BsonDocument("PaidMessages", Positive()) });
        var reversals = Transactions(true, incoming: true);
        reversals.Add("$or", new BsonArray { new BsonDocument("Offer", true), new BsonDocument("PaidMessages", Positive()), new BsonDocument("StargiftResale", true) });
        var chargebacks = Transactions(true);
        chargebacks.Add("PeerKind", new BsonDocument("$in", new BsonArray
            { StarsTransactionPeerKind.AppStore, StarsTransactionPeerKind.PlayMarket, StarsTransactionPeerKind.PremiumBot, StarsTransactionPeerKind.Fragment }));

        var pipeline = new[]
        {
            new BsonDocument("$match", purchases), WeightedSum("$Amount", -100),
            Include(StarsTransactions, secondary, "$Amount", -20),
            Include(StarsTransactions, reversals, "$Amount", -20),
            Include(StarsTransactions, chargebacks, "$Amount", 1000),
            Include(StarGiftAuctionService.AcquiredCollection, new BsonDocument
                { { "UserId", userId }, { "BidAmount", Positive() } }, "$BidAmount", 100),
            Include("star-gift-offers", new BsonDocument
                { { "SenderUserId", userId }, { "Ton", NotTrue() }, { "Resolved", true }, { "PriceAmount", Positive() } }, "$PriceAmount", 20),
            Include("saved-star-gifts", new BsonDocument
                { { "OwnerUserId", userId }, { "OwnerChannelId", new BsonDocument("$not", Positive()) },
                  { "Converted", true }, { "Stars", Positive() } }, "$Stars", -85),
            Include("suggested_post_settlements", new BsonDocument
                { { "AuthorUserId", userId }, { "Status", SuggestedPostSettlementDocument.StatusSuccess },
                  { "Currency", ChannelRevenueHelper.StarsCurrency } },
                new BsonDocument("$cond", new BsonArray { new BsonDocument("$gt", new BsonArray { "$GrossAmount", 0 }), "$GrossAmount", "$Amount" }), 20),
            new BsonDocument("$group", new BsonDocument { { "_id", BsonNull.Value }, { "total", new BsonDocument("$sum", "$points") } })
        };
        using var cursor = await database.GetCollection<BsonDocument>(StarsTransactions).AggregateAsync<BsonDocument>(pipeline);
        var result = await cursor.FirstOrDefaultAsync();
        return result == null ? 0 : (long)Math.Clamp(result["total"].ToDecimal() / 100m, long.MinValue, long.MaxValue);
    }
}
