using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>Resumable settlement for the standalone MongoDB deployment.</summary>
internal sealed class PaidReactionSettlement(IMongoDatabase db)
{
    private readonly IMongoCollection<BsonDocument> receipts = db.GetCollection<BsonDocument>("paid_reaction_sent");
    private static readonly FilterDefinitionBuilder<BsonDocument> F = Builders<BsonDocument>.Filter;
    private static readonly UpdateDefinitionBuilder<BsonDocument> U = Builders<BsonDocument>.Update;

    public async Task<BsonDocument> OpenAsync(long user, long channel, int msg, long random, int count,
        PaidReactionPrivacySetting privacy)
    {
        var id = $"paid-reaction-{user}-{random}";
        var receipt = await receipts.FindOneAndUpdateAsync(F.Eq("_id", id),
            U.SetOnInsert("UserId", user).SetOnInsert("RandomId", random).SetOnInsert("ChannelId", channel)
                .SetOnInsert("MsgId", msg).SetOnInsert("Count", count).SetOnInsert("Privacy", (int)privacy.Type)
                .SetOnInsert("AsPeer", privacy.PeerId).SetOnInsert("Date", DateTime.UtcNow.ToTimestamp()),
            new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After });
        // Older receipts only recorded the random ID. Reusing one must never cause another debit.
        if (receipt.GetValue("ChannelId", 0).ToInt64() != channel || receipt["MsgId"].ToInt32() != msg ||
            receipt["Count"].ToInt32() != count)
            RpcErrors.RpcErrors400.RandomIdInvalid.ThrowRpcError();
        return receipt;
    }

    public async Task<int> SettleAsync(BsonDocument receipt)
    {
        await WalletIndexes.EnsureAsync(db);
        var id = receipt["_id"].AsString;
        var user = receipt["UserId"].ToInt64();
        var channel = receipt["ChannelId"].ToInt64();
        var msg = receipt["MsgId"].ToInt32();
        var count = receipt["Count"].ToInt32();
        var date = receipt["Date"].ToInt32();

        await ApplyOnceAsync(id, "Debited", "star-balances", F.Eq("UserId", user), count, U.Inc("Balance", -(long)count));
        var revenueKey = F.Eq("PeerId", channel) & F.Eq("Currency", ChannelRevenueHelper.StarsCurrency);
        await ApplyOnceAsync(id, "Credited", ChannelRevenueHelper.BalanceCollection, revenueKey, 0,
            U.Inc("OverallRevenue", (long)count).Inc("CurrentBalance", (long)count));

        var ledger = U.SetOnInsert("TransactionId", id).SetOnInsert("Date", date)
            .SetOnInsert("MsgId", msg).SetOnInsert("Reaction", true);
        var upsert = new UpdateOptions { IsUpsert = true };
        await db.GetCollection<BsonDocument>("star-transactions").UpdateOneAsync(F.Eq("_id", id),
            ledger.SetOnInsert("UserId", user).SetOnInsert("PeerChannelId", channel).SetOnInsert("Amount", -(long)count), upsert);
        await db.GetCollection<BsonDocument>(ChannelRevenueHelper.TransactionCollection).UpdateOneAsync(F.Eq("_id", id),
            ledger.SetOnInsert("PeerId", channel).SetOnInsert("SourceUserId", user).SetOnInsert("Amount", (long)count)
                .SetOnInsert("Currency", ChannelRevenueHelper.StarsCurrency).SetOnInsert("Title", "Paid reaction"), upsert);

        var total = await receipts.Aggregate().Match(F.Eq("UserId", user) & F.Eq("ChannelId", channel) &
                F.Eq("MsgId", msg) & F.Eq("Credited", true))
            .Group(new BsonDocument { ["_id"] = BsonNull.Value, ["Total"] = new BsonDocument("$sum", "$Count") })
            .FirstAsync();
        return total["Total"].ToInt32();
    }

    public Task CompleteAsync(BsonDocument receipt) =>
        receipts.UpdateOneAsync(F.Eq("_id", receipt["_id"]), U.Set("Completed", true));

    // The wallet holds one receipt ID alongside the balance. Before replacing that ID, every
    // writer acknowledges its predecessor in the journal. A crash on either side of the
    // balance update is recoverable, and overlapping sends compare-and-swap the same marker.
    private async Task ApplyOnceAsync(string id, string stage, string collection,
        FilterDefinition<BsonDocument> owner, int debit, UpdateDefinition<BsonDocument> change)
    {
        var wallets = db.GetCollection<BsonDocument>(collection);
        const string marker = "LastPaidReaction";
        while (true)
        {
            var wallet = await wallets.Find(owner).Project(Builders<BsonDocument>.Projection.Include(marker).Include("Balance"))
                .FirstOrDefaultAsync();
            var last = wallet?.GetValue(marker, BsonNull.Value) ?? BsonNull.Value;
            if (last.IsString)
                await receipts.UpdateOneAsync(F.Eq("_id", last), U.Set(stage, true));

            if (await receipts.Find(F.Eq("_id", id) & F.Eq(stage, true)).AnyAsync())
                return;

            if (debit > 0 && (wallet?.GetValue("Balance", 0).ToInt64() ?? 0) < debit)
                RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();

            var filter = owner & F.Eq(marker, last);
            if (debit > 0)
                filter &= F.Gte("Balance", (long)debit);
            try
            {
                var written = await wallets.UpdateOneAsync(filter, change.Set(marker, id),
                    new UpdateOptions { IsUpsert = wallet == null && debit == 0 });
                if (written.ModifiedCount > 0 || written.UpsertedId != null)
                {
                    await receipts.UpdateOneAsync(F.Eq("_id", id), U.Set(stage, true));
                    return;
                }
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                // Another sender created the channel's first revenue balance.
            }
        }
    }
}
