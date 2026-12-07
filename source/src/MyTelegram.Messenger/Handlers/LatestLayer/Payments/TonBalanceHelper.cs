using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// TON balance/transaction storage. All amounts are in nanotons (1 TON = 1_000_000_000 nanotons),
/// matching <see cref="TStarsTonAmount"/> semantics.
/// </summary>
public static class TonBalanceHelper
{
    public const string BalanceCollection = "ton-balances";
    public const string TransactionCollection = "ton-transactions";

    public static async Task<long> GetBalanceAsync(IMongoDatabase db, long userId)
    {
        var doc = await db.GetCollection<TonBalanceDocument>(BalanceCollection)
            .Find(x => x.UserId == userId).FirstOrDefaultAsync();
        return doc?.Balance ?? 0;
    }

    public static async Task<long> AddBalanceAsync(IMongoDatabase db, long userId, long deltaNanos)
    {
        await WalletIndexes.EnsureAsync(db);
        var col = db.GetCollection<TonBalanceDocument>(BalanceCollection);
        var result = await col.FindOneAndUpdateAsync(
            x => x.UserId == userId,
            Builders<TonBalanceDocument>.Update.Inc(x => x.Balance, deltaNanos),
            new FindOneAndUpdateOptions<TonBalanceDocument> { ReturnDocument = ReturnDocument.After, IsUpsert = true }
        );
        return result?.Balance ?? deltaNanos;
    }

    /// <summary>
    /// Atomically debits <paramref name="amountNanos"/> only when the balance covers it, see
    /// <see cref="StarsBalanceHelper.TryDebitAsync"/>.
    /// </summary>
    public static async Task<bool> TryDebitAsync(IMongoDatabase db, long userId, long amountNanos)
    {
        if (amountNanos <= 0)
        {
            return false;
        }

        var result = await db.GetCollection<TonBalanceDocument>(BalanceCollection).FindOneAndUpdateAsync(
            x => x.UserId == userId && x.Balance >= amountNanos,
            Builders<TonBalanceDocument>.Update.Inc(x => x.Balance, -amountNanos),
            new FindOneAndUpdateOptions<TonBalanceDocument> { ReturnDocument = ReturnDocument.After });
        return result != null;
    }

    /// <summary>
    /// Debits <paramref name="amount"/> atomically or fails with <c>BALANCE_TOO_LOW</c>; a
    /// non-positive amount has nothing to debit and succeeds without touching the balance.
    /// </summary>
    public static async Task DebitOrThrowAsync(IMongoDatabase db, long userId, long amount)
    {
        if (amount > 0 && !await TryDebitAsync(db, userId, amount))
        {
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
        }
    }

    public static async Task<long> GetOverallRevenueAsync(IMongoDatabase db, long userId, long currentBalance)
    {
        var filter = Builders<BsonDocument>.Filter.Eq("UserId", userId) &
                     Builders<BsonDocument>.Filter.Gt("Amount", 0L) &
                     Builders<BsonDocument>.Filter.Ne("Refund", true);
        var docs = await db.GetCollection<BsonDocument>(TransactionCollection).Find(filter).ToListAsync();

        long total = 0;
        foreach (var doc in docs)
        {
            total += StarsBalanceHelper.ReadBsonLong(doc, "Amount");
        }

        return total > 0 ? total : Math.Max(0L, currentBalance);
    }

    /// <summary>
    /// Credits bot ad revenue proceeds (50% share of sponsored message impressions) in nanograms
    /// and merges views within the same UTC hour into a single <c>starsTransactionPeerAds</c> row
    /// with <c>ads_proceeds_from_date</c>/<c>ads_proceeds_to_date</c>.
    /// </summary>
    public static async Task<long> CreditAdProceedsAsync(
        IMongoDatabase db,
        long botUserId,
        long amountNanos,
        int nowUnix)
    {
        if (amountNanos <= 0)
            throw new ArgumentOutOfRangeException(nameof(amountNanos), "Ad proceeds credit must be positive.");

        var newBalance = await AddBalanceAsync(db, botUserId, amountNanos);

        var fromDate = nowUnix - nowUnix % ChannelRevenueHelper.AdProceedsBucketSeconds;
        var toDate = fromDate + ChannelRevenueHelper.AdProceedsBucketSeconds;
        var bucketId = $"ads:{botUserId}:{fromDate}";

        var txCol = db.GetCollection<TonTransactionDocument>(TransactionCollection);
        var txUpdate = Builders<TonTransactionDocument>.Update
            .SetOnInsert(x => x.Id, bucketId)
            .SetOnInsert(x => x.TransactionId, bucketId)
            .SetOnInsert(x => x.UserId, botUserId)
            .SetOnInsert(x => x.PeerKind, StarsTransactionPeerKind.Ads)
            .SetOnInsert(x => x.AdsProceedsFromDate, fromDate)
            .SetOnInsert(x => x.AdsProceedsToDate, toDate)
            .SetOnInsert(x => x.Refund, false)
            .SetOnInsert(x => x.Gift, false)
            .Set(x => x.Date, nowUnix)
            .Inc(x => x.Amount, amountNanos);
        await txCol.UpdateOneAsync(x => x.Id == bucketId, txUpdate, new UpdateOptions { IsUpsert = true });

        return newBalance;
    }

    public static async Task<string> AddTransactionAsync(IMongoDatabase db,
        long userId,
        long amountNanos,
        bool gift = false,
        bool refund = false,
        long? peerUserId = null,
        long? peerChannelId = null,
        string? title = null,
        string? description = null,
        int? paidMessages = null,
        string? transactionId = null,
        string? peerKind = null,
        bool pending = false,
        bool failed = false,
        int? transactionDate = null,
        string? transactionUrl = null,
        int? adsProceedsFromDate = null,
        int? adsProceedsToDate = null,
        bool stargiftResale = false,
        bool offer = false,
        string? stargiftSlug = null,
        int? starrefCommissionPermille = null,
        long? starrefPeerUserId = null,
        long? starrefPeerChannelId = null,
        long? starrefAmount = null)
    {
        var rowId = Guid.NewGuid().ToString("N");
        transactionId ??= rowId;
        await db.GetCollection<TonTransactionDocument>(TransactionCollection).InsertOneAsync(new TonTransactionDocument
        {
            Id = rowId,
            TransactionId = transactionId,
            UserId = userId,
            Amount = amountNanos,
            Date = DateTime.UtcNow.ToTimestamp(),
            Gift = gift,
            Refund = refund,
            Pending = pending,
            Failed = failed,
            StargiftResale = stargiftResale,
            Offer = offer,
            StargiftSlug = stargiftSlug,
            PeerUserId = peerUserId,
            PeerChannelId = peerChannelId,
            PeerKind = peerKind,
            Title = title,
            Description = description,
            TransactionDate = transactionDate,
            TransactionUrl = transactionUrl,
            AdsProceedsFromDate = adsProceedsFromDate,
            AdsProceedsToDate = adsProceedsToDate,
            StarrefCommissionPermille = starrefCommissionPermille,
            StarrefPeerUserId = starrefPeerUserId,
            StarrefPeerChannelId = starrefPeerChannelId,
            StarrefAmount = starrefAmount,
            PaidMessages = paidMessages,
        });
        return transactionId;
    }

    public static TStarsTransaction ToTl(TonTransactionDocument doc)
    {
        var peer = StarsBalanceHelper.BuildPeer(doc.PeerUserId, doc.PeerChannelId, doc.PeerKind);
        var hasTxCompletion = doc.TransactionDate.HasValue && !string.IsNullOrEmpty(doc.TransactionUrl);
        IPeer? starrefPeer = doc.StarrefPeerUserId.HasValue
            ? new TPeerUser { UserId = doc.StarrefPeerUserId.Value }
            : doc.StarrefPeerChannelId.HasValue
                ? new TPeerChannel { ChannelId = doc.StarrefPeerChannelId.Value }
                : null;
        var hasStarrefPair = starrefPeer != null && doc.StarrefAmount.HasValue;
        var hasAdsProceeds = doc.AdsProceedsFromDate is > 0
            && doc.AdsProceedsToDate.HasValue
            && doc.AdsProceedsFromDate.Value <= doc.AdsProceedsToDate.Value;

        return new TStarsTransaction
        {
            Id = doc.TransactionId,
            Amount = new TStarsTonAmount { Amount = doc.Amount },
            Date = doc.Date,
            Peer = peer,
            Gift = doc.Gift,
            Refund = doc.Refund,
            Pending = doc.Pending,
            Failed = doc.Failed,
            StargiftResale = doc.StargiftResale,
            Offer = doc.Offer,
            Title = doc.Title,
            Description = doc.Description,
            TransactionDate = hasTxCompletion ? doc.TransactionDate : null,
            TransactionUrl = hasTxCompletion ? doc.TransactionUrl : null,
            AdsProceedsFromDate = hasAdsProceeds ? doc.AdsProceedsFromDate : null,
            AdsProceedsToDate = hasAdsProceeds ? doc.AdsProceedsToDate : null,
            StarrefCommissionPermille = doc.StarrefCommissionPermille,
            StarrefPeer = hasStarrefPair ? starrefPeer : null,
            StarrefAmount = hasStarrefPair ? new TStarsTonAmount { Amount = doc.StarrefAmount!.Value } : null,
            PaidMessages = doc.PaidMessages,
        };
    }

    public static TStarsTransaction BsonToTl(BsonDocument doc)
    {
        var transactionId = StarsBalanceHelper.ReadBsonString(doc, "TransactionId")
            ?? (doc.TryGetValue("_id", out var idVal) ? idVal.ToString() : string.Empty)
            ?? string.Empty;
        var amount = StarsBalanceHelper.ReadBsonLong(doc, "Amount");
        var date = (int)StarsBalanceHelper.ReadBsonLong(doc, "Date");
        var gift = StarsBalanceHelper.ReadBsonBool(doc, "Gift");
        var refund = StarsBalanceHelper.ReadBsonBool(doc, "Refund");
        var pending = StarsBalanceHelper.ReadBsonBool(doc, "Pending");
        var failed = StarsBalanceHelper.ReadBsonBool(doc, "Failed");
        var stargiftResale = StarsBalanceHelper.ReadBsonBool(doc, "StargiftResale");
        var offer = StarsBalanceHelper.ReadBsonBool(doc, "Offer");
        var title = StarsBalanceHelper.ReadBsonString(doc, "Title");
        var description = StarsBalanceHelper.ReadBsonString(doc, "Description");
        var paidMessages = StarsBalanceHelper.ReadBsonNullableInt(doc, "PaidMessages");
        var peerUserId = StarsBalanceHelper.ReadBsonNullableLong(doc, "PeerUserId");
        var peerChannelId = StarsBalanceHelper.ReadBsonNullableLong(doc, "PeerChannelId");
        var peerKind = StarsBalanceHelper.ReadBsonString(doc, "PeerKind");

        var transactionDate = StarsBalanceHelper.ReadBsonNullableInt(doc, "TransactionDate");
        var transactionUrl = StarsBalanceHelper.ReadBsonString(doc, "TransactionUrl");
        var hasTxCompletion = transactionDate.HasValue && !string.IsNullOrEmpty(transactionUrl);

        var adsFrom = StarsBalanceHelper.ReadBsonNullableInt(doc, "AdsProceedsFromDate");
        var adsTo = StarsBalanceHelper.ReadBsonNullableInt(doc, "AdsProceedsToDate");
        var hasAdsProceeds = adsFrom is > 0 && adsTo.HasValue && adsFrom.Value <= adsTo.Value;

        var starrefCommission = StarsBalanceHelper.ReadBsonNullableInt(doc, "StarrefCommissionPermille");
        var starrefPeerUserId = StarsBalanceHelper.ReadBsonNullableLong(doc, "StarrefPeerUserId");
        var starrefPeerChannelId = StarsBalanceHelper.ReadBsonNullableLong(doc, "StarrefPeerChannelId");
        var starrefAmount = StarsBalanceHelper.ReadBsonNullableLong(doc, "StarrefAmount");
        IPeer? starrefPeer = starrefPeerUserId.HasValue
            ? new TPeerUser { UserId = starrefPeerUserId.Value }
            : starrefPeerChannelId.HasValue
                ? new TPeerChannel { ChannelId = starrefPeerChannelId.Value }
                : null;
        var hasStarrefPair = starrefPeer != null && starrefAmount.HasValue;

        var peer = StarsBalanceHelper.BuildPeer(peerUserId, peerChannelId, peerKind);

        return new TStarsTransaction
        {
            Id = transactionId,
            Amount = new TStarsTonAmount { Amount = amount },
            Date = date,
            Peer = peer,
            Gift = gift,
            Refund = refund,
            Pending = pending,
            Failed = failed,
            StargiftResale = stargiftResale,
            Offer = offer,
            Title = title,
            Description = description,
            TransactionDate = hasTxCompletion ? transactionDate : null,
            TransactionUrl = hasTxCompletion ? transactionUrl : null,
            AdsProceedsFromDate = hasAdsProceeds ? adsFrom : null,
            AdsProceedsToDate = hasAdsProceeds ? adsTo : null,
            StarrefCommissionPermille = starrefCommission,
            StarrefPeer = hasStarrefPair ? starrefPeer : null,
            StarrefAmount = hasStarrefPair ? new TStarsTonAmount { Amount = starrefAmount!.Value } : null,
            PaidMessages = paidMessages,
        };
    }
}
