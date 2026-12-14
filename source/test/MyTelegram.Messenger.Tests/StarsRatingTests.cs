using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Handlers.LatestLayer.Users;
using MyTelegram.Messenger.Tests.Stats;

namespace MyTelegram.Messenger.Tests;

public class StarsRatingTests
{
    [Theory]
    [InlineData(-85, -1, -85, 0L)]
    [InlineData(999, 1, 0, 1000L)]
    [InlineData(1000, 2, 1000, 3000L)]
    [InlineData(3000000000L, 15, 3000000000L, 9000000000L)]
    [InlineData(long.MaxValue, 34, 3486784401000000000L, null)]
    public void Thresholds(long points, int level, long current, long? next)
    {
        var rating = GetFullUserHandler.Rating(points);
        rating.Stars.ShouldBe(points);
        rating.Level.ShouldBe(level);
        rating.CurrentLevelStars.ShouldBe(current);
        rating.NextLevelStars.ShouldBe(next);
    }

    [RequiresMongoDbFact]
    public async Task Counts_only_successful_payments_and_applies_reversals_once()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var database = mongo.Database;
        var transactions = database.GetCollection<BsonDocument>("star-transactions");
        Task<long> Points() => StarsLedgerQuery.RatingAsync(database, 7);
        (await Points()).ShouldBe(0);
        await transactions.InsertManyAsync([
            new() { { "UserId", 7 }, { "Amount", -100.0 }, { "Gift", true }, { "PeerUserId", 8 } },
            new() { { "UserId", 7 }, { "Amount", -50 }, { "Gift", true }, { "StargiftResale", true }, { "PeerUserId", 8 } },
            new() { { "UserId", 7 }, { "Amount", -10 }, { "PaidMessages", 1 } },
            new() { { "UserId", 7 }, { "Amount", 5 }, { "PaidMessages", 1 }, { "Refund", true } },
            new() { { "UserId", 7 }, { "Amount", -50 }, { "PaidMessages", 1 }, { "Failed", true } },
            new() { { "UserId", 7 }, { "Amount", -50 }, { "PaidMessages", 1 }, { "Pending", true } },
            new() { { "UserId", 7 }, { "Amount", -50 }, { "Gift", true }, { "PeerUserId", 8 }, { "StargiftSlug", "transfer" } },
            new() { { "UserId", 8 }, { "Amount", -500 }, { "PaidMessages", 1 } }
        ]);
        (await Points()).ShouldBe(111);
        await database.GetCollection<BsonDocument>("saved-star-gifts").InsertOneAsync(new()
            { { "OwnerUserId", 7 }, { "Converted", true }, { "Stars", 100L } });
        await transactions.InsertOneAsync(new() { { "UserId", 7 }, { "Amount", -10 }, { "Refund", true }, { "PeerKind", "AppStore" } });
        (await Points()).ShouldBe(-74);
        await database.GetCollection<BsonDocument>("star-gift-auction-acquired").InsertOneAsync(new()
            { { "UserId", 7 }, { "BidAmount", 100 } });
        await database.GetCollection<BsonDocument>("suggested_post_settlements").InsertOneAsync(new()
            { { "AuthorUserId", 7 }, { "Currency", "stars" }, { "Status", "success" }, { "GrossAmount", 100 } });
        await database.GetCollection<BsonDocument>("star-gift-offers").InsertOneAsync(new()
            { { "SenderUserId", 7 }, { "Resolved", true }, { "PriceAmount", 100 } });
        await transactions.InsertOneAsync(new() { { "UserId", 7 }, { "Amount", 100 }, { "Refund", true }, { "Offer", true } });
        (await Points()).ShouldBe(46);
    }
}
