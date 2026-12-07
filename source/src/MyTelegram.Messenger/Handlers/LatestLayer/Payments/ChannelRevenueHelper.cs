using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Channel/bot revenue ledger. Funds for paid messages, paid reactions, paid media and
/// suggested-post settlements are credited HERE (not to the owner user's wallet).
/// The owner can later withdraw via <c>payments.getStarsRevenueWithdrawalUrl</c>.
/// </summary>
public static class ChannelRevenueHelper
{
    public const string BalanceCollection = "channel-revenue-balances";
    public const string TransactionCollection = "channel-revenue-transactions";

    public const string StarsCurrency = "stars";
    public const string TonCurrency = "ton";

    /// <summary>
    /// <c>starsRevenueStatus.withdrawal_enabled</c> default when no Fragment withdrawal backend is configured.
    /// See https://corefork.telegram.org/api/stars#withdrawing-revenue
    /// </summary>
    public const bool WithdrawalEnabled = false;

    public static bool IsWithdrawalEnabled(StarsConfig? starsConfig) =>
        !string.IsNullOrWhiteSpace(starsConfig?.WithdrawalUrl);

    public const int AdProceedsBucketSeconds = 3600;

    public const int NanoStarsPerStar = 1_000_000_000;

    public static async Task<(long Current, long Overall)> GetBalanceAsync(IMongoDatabase db, long peerId, string currency)
    {
        var (current, _, overall, _) = await GetBalanceWithNanosAsync(db, peerId, currency);
        return (current, overall);
    }

    public static async Task<(long Current, int CurrentNanos, long Overall, int OverallNanos)> GetBalanceWithNanosAsync(
        IMongoDatabase db, long peerId, string currency)
    {
        var doc = await db.GetCollection<ChannelRevenueDocument>(BalanceCollection)
            .Find(x => x.PeerId == peerId && x.Currency == currency)
            .FirstOrDefaultAsync();
        if (doc == null)
        {
            return (0, 0, 0, 0);
        }

        if (currency == TonCurrency)
        {
            return (doc.CurrentBalance, 0, doc.OverallRevenue, 0);
        }

        var (current, currentNanos) = NormalizeStars(doc.CurrentBalance, doc.CurrentBalanceNanos);
        var (overall, overallNanos) = NormalizeStars(doc.OverallRevenue, doc.OverallRevenueNanos);
        return (current, currentNanos, overall, overallNanos);
    }

    private static (long Whole, int Nanos) NormalizeStars(long whole, long nanos)
    {
        if (nanos is >= 0 and < NanoStarsPerStar)
        {
            return (whole, (int)nanos);
        }

        var carry = nanos / NanoStarsPerStar;
        var rem = nanos % NanoStarsPerStar;
        if (rem < 0)
        {
            carry -= 1;
            rem += NanoStarsPerStar;
        }

        return (whole + carry, (int)rem);
    }

    public static async Task<ChannelRevenueDocument> CreditAsync(IMongoDatabase db, long peerId, string currency, long amount,
        long? sourceUserId = null, long? sourceChannelId = null, string? title = null, string? description = null,
        int? msgId = null, TVector<IMessageMedia>? extendedMedia = null, bool reaction = false, string? transactionId = null,
        string? subscriptionId = null, int? subscriptionPeriod = null, int nanos = 0, int? paidMessages = null,
        string? peerKind = null, bool pending = false, bool failed = false, int? transactionDate = null,
        string? transactionUrl = null, int? adsProceedsFromDate = null, int? adsProceedsToDate = null,
        int? starrefCommissionPermille = null, long? starrefPeerUserId = null, long? starrefPeerChannelId = null,
        long? starrefAmount = null, bool stargiftResale = false, bool offer = false, string? stargiftSlug = null)
    {
        if (currency == TonCurrency)
        {
            nanos = 0;
        }
        else if (nanos != 0)
        {
            (amount, nanos) = NormalizeStars(amount, nanos);
        }

        if (amount < 0 || (amount == 0 && nanos <= 0))
            throw new ArgumentOutOfRangeException(nameof(amount), "Credit must be positive.");

        await WalletIndexes.EnsureAsync(db);
        var col = db.GetCollection<ChannelRevenueDocument>(BalanceCollection);
        var filter = Builders<ChannelRevenueDocument>.Filter.Eq(x => x.PeerId, peerId) &
                     Builders<ChannelRevenueDocument>.Filter.Eq(x => x.Currency, currency);
        var update = Builders<ChannelRevenueDocument>.Update
            .Inc(x => x.CurrentBalance, amount)
            .Inc(x => x.OverallRevenue, amount);
        if (nanos != 0)
        {
            update = update
                .Inc(x => x.CurrentBalanceNanos, nanos)
                .Inc(x => x.OverallRevenueNanos, nanos);
        }
        var result = await col.FindOneAndUpdateAsync(filter, update, new FindOneAndUpdateOptions<ChannelRevenueDocument>
        {
            ReturnDocument = ReturnDocument.After,
            IsUpsert = true
        });

        // Fold any accumulated nanostars >= 1 Star back into whole Stars atomically so concurrent
        // fractional credits never lose precision or drift out of [0, 1_000_000_000).
        while (result != null && result.CurrentBalanceNanos >= NanoStarsPerStar)
        {
            var carryFilter = filter & Builders<ChannelRevenueDocument>.Filter.Gte(x => x.CurrentBalanceNanos, NanoStarsPerStar);
            var carryUpdate = Builders<ChannelRevenueDocument>.Update
                .Inc(x => x.CurrentBalance, 1)
                .Inc(x => x.CurrentBalanceNanos, -NanoStarsPerStar);
            var updated = await col.FindOneAndUpdateAsync(carryFilter, carryUpdate,
                new FindOneAndUpdateOptions<ChannelRevenueDocument> { ReturnDocument = ReturnDocument.After });
            if (updated == null) break;
            result = updated;
        }

        while (result != null && result.OverallRevenueNanos >= NanoStarsPerStar)
        {
            var carryFilter = filter & Builders<ChannelRevenueDocument>.Filter.Gte(x => x.OverallRevenueNanos, NanoStarsPerStar);
            var carryUpdate = Builders<ChannelRevenueDocument>.Update
                .Inc(x => x.OverallRevenue, 1)
                .Inc(x => x.OverallRevenueNanos, -NanoStarsPerStar);
            var updated = await col.FindOneAndUpdateAsync(carryFilter, carryUpdate,
                new FindOneAndUpdateOptions<ChannelRevenueDocument> { ReturnDocument = ReturnDocument.After });
            if (updated == null) break;
            result = updated;
        }

        await LogTransactionAsync(db, peerId, currency, amount, sourceUserId, sourceChannelId, refund: false, title, description, msgId, extendedMedia, reaction, transactionId,
            subscriptionId, subscriptionPeriod, nanos, paidMessages, peerKind, pending, failed, transactionDate, transactionUrl,
            adsProceedsFromDate, adsProceedsToDate, starrefCommissionPermille, starrefPeerUserId, starrefPeerChannelId, starrefAmount,
            stargiftResale, offer, stargiftSlug);
        return result!;
    }

    /// <summary>
    /// Credits channel ad revenue proceeds (50% share of sponsored message impressions) in nanograms
    /// and merges views within the same UTC hour into a single <c>starsTransactionPeerAds</c> ledger
    /// row with <c>ads_proceeds_from_date</c>/<c>ads_proceeds_to_date</c> (and null title/description,
    /// matching TDLib's <c>chatRevenueTransactionTypeSponsoredMessageEarnings</c> invariants).
    /// </summary>
    public static async Task<ChannelRevenueDocument> CreditAdProceedsAsync(
        IMongoDatabase db,
        long channelId,
        long amountNanos,
        int nowUnix)
    {
        if (amountNanos <= 0)
            throw new ArgumentOutOfRangeException(nameof(amountNanos), "Ad proceeds credit must be positive.");

        await WalletIndexes.EnsureAsync(db);
        var balCol = db.GetCollection<ChannelRevenueDocument>(BalanceCollection);
        var balFilter = Builders<ChannelRevenueDocument>.Filter.Eq(x => x.PeerId, channelId) &
                        Builders<ChannelRevenueDocument>.Filter.Eq(x => x.Currency, TonCurrency);
        var balUpdate = Builders<ChannelRevenueDocument>.Update
            .Inc(x => x.CurrentBalance, amountNanos)
            .Inc(x => x.OverallRevenue, amountNanos);
        var result = await balCol.FindOneAndUpdateAsync(balFilter, balUpdate, new FindOneAndUpdateOptions<ChannelRevenueDocument>
        {
            ReturnDocument = ReturnDocument.After,
            IsUpsert = true
        });

        var fromDate = nowUnix - nowUnix % AdProceedsBucketSeconds;
        var toDate = fromDate + AdProceedsBucketSeconds;
        var bucketId = $"ads:{channelId}:{fromDate}";

        var txCol = db.GetCollection<ChannelRevenueTransactionDocument>(TransactionCollection);
        var txUpdate = Builders<ChannelRevenueTransactionDocument>.Update
            .SetOnInsert(x => x.Id, bucketId)
            .SetOnInsert(x => x.TransactionId, bucketId)
            .SetOnInsert(x => x.PeerId, channelId)
            .SetOnInsert(x => x.Currency, TonCurrency)
            .SetOnInsert(x => x.PeerKind, StarsTransactionPeerKind.Ads)
            .SetOnInsert(x => x.AdsProceedsFromDate, fromDate)
            .SetOnInsert(x => x.AdsProceedsToDate, toDate)
            .SetOnInsert(x => x.Refund, false)
            .Set(x => x.Date, nowUnix)
            .Inc(x => x.Amount, amountNanos);
        await txCol.UpdateOneAsync(x => x.Id == bucketId, txUpdate, new UpdateOptions { IsUpsert = true });

        return result!;
    }

    /// <summary>
    /// Debit the channel's current balance (e.g. for withdrawal). Throws if not enough funds.
    /// OverallRevenue is preserved.
    /// </summary>
    public static async Task<ChannelRevenueDocument> DebitAsync(IMongoDatabase db, long peerId, string currency, long amount,
        long? targetUserId = null, string? title = null, string? description = null, bool refund = false,
        string? peerKind = null, bool pending = false, bool failed = false, int? transactionDate = null,
        string? transactionUrl = null, string? transactionId = null)
    {
        if (amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(amount), "Debit must be positive.");

        var col = db.GetCollection<ChannelRevenueDocument>(BalanceCollection);
        var filter = Builders<ChannelRevenueDocument>.Filter.Eq(x => x.PeerId, peerId) &
                     Builders<ChannelRevenueDocument>.Filter.Eq(x => x.Currency, currency) &
                     Builders<ChannelRevenueDocument>.Filter.Gte(x => x.CurrentBalance, amount);
        var update = Builders<ChannelRevenueDocument>.Update.Inc(x => x.CurrentBalance, -amount);
        var result = await col.FindOneAndUpdateAsync(filter, update, new FindOneAndUpdateOptions<ChannelRevenueDocument>
        {
            ReturnDocument = ReturnDocument.After
        });

        if (result == null)
        {
            throw new InvalidOperationException($"Insufficient {currency} balance on peer {peerId}.");
        }

        await LogTransactionAsync(db, peerId, currency, -amount, sourceUserId: targetUserId, sourceChannelId: null, refund, title, description,
            transactionId: transactionId, peerKind: peerKind, pending: pending, failed: failed,
            transactionDate: transactionDate, transactionUrl: transactionUrl);
        return result;
    }

    private static async Task LogTransactionAsync(IMongoDatabase db, long peerId, string currency, long amount,
        long? sourceUserId, long? sourceChannelId, bool refund, string? title, string? description,
        int? msgId = null, TVector<IMessageMedia>? extendedMedia = null, bool reaction = false,
        string? transactionId = null, string? subscriptionId = null, int? subscriptionPeriod = null,
        int nanos = 0, int? paidMessages = null, string? peerKind = null, bool pending = false, bool failed = false,
        int? transactionDate = null, string? transactionUrl = null, int? adsProceedsFromDate = null,
        int? adsProceedsToDate = null, int? starrefCommissionPermille = null, long? starrefPeerUserId = null,
        long? starrefPeerChannelId = null, long? starrefAmount = null, bool stargiftResale = false,
        bool offer = false, string? stargiftSlug = null)
    {
        var id = Guid.NewGuid().ToString("N");
        await db.GetCollection<ChannelRevenueTransactionDocument>(TransactionCollection).InsertOneAsync(new ChannelRevenueTransactionDocument
        {
            Id = id,
            // Shared with the payer's row when given, like both sides of a bot payment.
            TransactionId = transactionId ?? id,
            Reaction = reaction,
            StargiftResale = stargiftResale,
            Offer = offer,
            StargiftSlug = stargiftSlug,
            PaidMessages = paidMessages,
            PeerId = peerId,
            Currency = currency,
            Amount = amount,
            Nanos = nanos,
            Date = DateTime.UtcNow.ToTimestamp(),
            Refund = refund,
            Pending = pending,
            Failed = failed,
            SourceUserId = sourceUserId,
            SourceChannelId = sourceChannelId,
            PeerKind = peerKind,
            Title = title,
            Description = description,
            MsgId = msgId,
            ExtendedMedia = extendedMedia?.Select(x => x.ToBytes()).ToList(),
            TransactionDate = transactionDate,
            TransactionUrl = transactionUrl,
            AdsProceedsFromDate = adsProceedsFromDate,
            AdsProceedsToDate = adsProceedsToDate,
            StarrefCommissionPermille = starrefCommissionPermille,
            StarrefPeerUserId = starrefPeerUserId,
            StarrefPeerChannelId = starrefPeerChannelId,
            StarrefAmount = starrefAmount,
            SubscriptionId = subscriptionId,
            SubscriptionPeriod = subscriptionPeriod,
        });
    }

    public static IStarsAmount BuildAmount(string currency, long amount, int nanos = 0)
        => currency == TonCurrency
            ? new TStarsTonAmount { Amount = amount }
            : new TStarsAmount { Amount = amount, Nanos = nanos };

    public static TStarsTransaction ToTl(ChannelRevenueTransactionDocument doc)
    {
        var peer = StarsBalanceHelper.BuildPeer(doc.SourceUserId, doc.SourceChannelId, doc.PeerKind);

        // Paired TL conditional flags must be populated together or left both null:
        // flags.5: transaction_date + transaction_url
        var hasTxCompletion = doc.TransactionDate.HasValue && !string.IsNullOrEmpty(doc.TransactionUrl);
        // flags.17: starref_peer + starref_amount
        IPeer? starrefPeer = doc.StarrefPeerUserId.HasValue
            ? new TPeerUser { UserId = doc.StarrefPeerUserId.Value }
            : doc.StarrefPeerChannelId.HasValue
                ? new TPeerChannel { ChannelId = doc.StarrefPeerChannelId.Value }
                : null;
        var hasStarrefPair = starrefPeer != null && doc.StarrefAmount.HasValue;
        // flags.23: ads_proceeds_from_date + ads_proceeds_to_date
        var hasAdsProceeds = doc.AdsProceedsFromDate is > 0
            && doc.AdsProceedsToDate.HasValue
            && doc.AdsProceedsFromDate.Value <= doc.AdsProceedsToDate.Value;

        return new TStarsTransaction
        {
            Id = doc.TransactionId,
            Amount = BuildAmount(doc.Currency, doc.Amount, doc.Nanos),
            Date = doc.Date,
            Peer = peer,
            Refund = doc.Refund,
            Pending = doc.Pending,
            Failed = doc.Failed,
            Reaction = doc.Reaction,
            StargiftResale = doc.StargiftResale,
            Offer = doc.Offer,
            PaidMessages = doc.PaidMessages,
            Title = doc.Title,
            Description = doc.Description,
            MsgId = doc.MsgId,
            TransactionDate = hasTxCompletion ? doc.TransactionDate : null,
            TransactionUrl = hasTxCompletion ? doc.TransactionUrl : null,
            AdsProceedsFromDate = hasAdsProceeds ? doc.AdsProceedsFromDate : null,
            AdsProceedsToDate = hasAdsProceeds ? doc.AdsProceedsToDate : null,
            StarrefCommissionPermille = doc.StarrefCommissionPermille,
            StarrefPeer = hasStarrefPair ? starrefPeer : null,
            StarrefAmount = hasStarrefPair ? BuildAmount(doc.Currency, doc.StarrefAmount!.Value) : null,
            SubscriptionPeriod = doc.SubscriptionPeriod,
            ExtendedMedia = doc.ExtendedMedia?.Count > 0
                ? new TVector<IMessageMedia>(doc.ExtendedMedia.Select(x =>
                {
                    var memory = new ReadOnlyMemory<byte>(x);
                    return memory.Read<IMessageMedia>();
                }).ToList())
                : null,
        };
    }
}
