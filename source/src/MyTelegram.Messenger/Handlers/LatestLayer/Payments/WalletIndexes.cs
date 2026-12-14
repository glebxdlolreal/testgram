using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Unique keys for the wallet collections. Credits are upserts; without a unique index two concurrent
/// upserts for an owner who has no row yet each insert one, splitting the balance across documents that
/// every later read and debit sees only one of. With the index MongoDB retries the losing upsert as an
/// update, so concurrent first credits land on a single row.
/// </summary>
internal static class WalletIndexes
{
    private static readonly object Lock = new();
    private static Task? _init;

    public static Task EnsureAsync(IMongoDatabase db)
    {
        lock (Lock)
        {
            if (_init is null || _init.IsFaulted || _init.IsCanceled)
            {
                _init = CreateAsync(db);
            }

            return _init;
        }
    }

    private static async Task CreateAsync(IMongoDatabase db)
    {
        foreach (var (collection, field) in new[]
        {
            ("star-transactions", "UserId"), ("star-gift-auction-acquired", "UserId"),
            ("star-gift-offers", "SenderUserId"), ("suggested_post_settlements", "AuthorUserId")
        })
        {
            await db.GetCollection<BsonDocument>(collection).Indexes.CreateOneAsync(
                new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending(field)));
        }

        // Legacy rows keyed only by `_id` carry no UserId; the partial filter keeps them from colliding.
        var hasUserId = new BsonDocument("UserId", new BsonDocument("$exists", true));
        foreach (var name in new[] { "star-balances", TonBalanceHelper.BalanceCollection })
        {
            await db.GetCollection<BsonDocument>(name).Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("UserId"),
                new CreateIndexOptions<BsonDocument>
                {
                    Name = "wallet_user_unique", Unique = true, PartialFilterExpression = hasUserId
                }));
        }

        await db.GetCollection<BsonDocument>("paid_reaction_sent").Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("UserId").Ascending("ChannelId").Ascending("MsgId").Ascending("Credited"),
            new CreateIndexOptions { Name = "paid_reaction_message_total" }));

        await db.GetCollection<BsonDocument>(ChannelRevenueHelper.BalanceCollection).Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("PeerId").Ascending("Currency"),
                new CreateIndexOptions { Name = "revenue_peer_currency_unique", Unique = true }));
    }
}
