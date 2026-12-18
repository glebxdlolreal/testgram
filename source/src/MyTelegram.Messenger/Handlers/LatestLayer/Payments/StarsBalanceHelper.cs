using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

public static class StarsBalanceHelper
{
    // Offline compensation only. A crash after the debit but before the journal advances
    // must leave a receipt in the same atomic write as the balance change.
    internal static async Task<bool> ApplyRecoveryDeltaAsync(IMongoDatabase db, BsonDocument before,
        long delta, string receipt)
    {
        var balance = before["Balance"].ToInt64();
        if (delta == 0 || checked(balance + delta) < 0) return false;
        await WalletIndexes.EnsureAsync(db);
        var filter = new BsonDocument
        {
            { "UserId", before["UserId"] }, { "_id", before["_id"] },
            { "Balance", new BsonDocument { { "$eq", balance }, { "$gte", Math.Max(0L, -delta) } } },
            { "RecoveryReceipts", new BsonDocument("$ne", receipt) },
            { "$expr", new BsonDocument("$eq", new BsonArray { "$$ROOT", new BsonDocument("$literal", before) }) }
        };
        var result = await db.GetCollection<BsonDocument>("star-balances").UpdateOneAsync(filter,
            Builders<BsonDocument>.Update.Inc("Balance", delta).AddToSet("RecoveryReceipts", receipt));
        return result.ModifiedCount == 1;
    }

    public static async Task<TStarsAmount> GetRevenueAmountAsync(IMongoDatabase db, long userId)
    {
        var filter = Builders<BsonDocument>.Filter.Eq("UserId", userId) &
                     (Builders<BsonDocument>.Filter.Gt("Amount", 0L) | Builders<BsonDocument>.Filter.Gt("Nanos", 0)) &
                     Builders<BsonDocument>.Filter.Ne("Refund", true);
        var docs = await db.GetCollection<BsonDocument>("star-transactions").Find(filter).ToListAsync();

        long total = 0;
        long nanos = 0;
        foreach (var doc in docs)
        {
            total += ReadBsonLong(doc, "Amount");
            nanos += ReadBsonLong(doc, "Nanos");
        }

        return new TStarsAmount { Amount = total + nanos / 1_000_000_000, Nanos = (int)(nanos % 1_000_000_000) };
    }

    internal static long ReadBsonLong(BsonDocument doc, string name) =>
        doc.TryGetValue(name, out var v) && !v.IsBsonNull
            ? v.BsonType switch
            {
                BsonType.Int64 => v.AsInt64,
                BsonType.Int32 => v.AsInt32,
                BsonType.Double => (long)v.AsDouble,
                _ => 0L
            }
            : 0L;

    internal static long? ReadBsonNullableLong(BsonDocument doc, string name) =>
        doc.TryGetValue(name, out var v) && !v.IsBsonNull
            ? v.BsonType switch
            {
                BsonType.Int64 => v.AsInt64,
                BsonType.Int32 => v.AsInt32,
                BsonType.Double => (long)v.AsDouble,
                _ => null
            }
            : null;

    internal static int? ReadBsonNullableInt(BsonDocument doc, string name) =>
        doc.TryGetValue(name, out var v) && !v.IsBsonNull
            ? v.BsonType switch
            {
                BsonType.Int32 => v.AsInt32,
                BsonType.Int64 => (int)v.AsInt64,
                BsonType.Double => (int)v.AsDouble,
                _ => null
            }
            : null;

    internal static bool ReadBsonBool(BsonDocument doc, string name) =>
        doc.TryGetValue(name, out var v) && v.IsBoolean && v.AsBoolean;

    internal static string? ReadBsonString(BsonDocument doc, string name) =>
        doc.TryGetValue(name, out var v) && v.IsString ? v.AsString : null;

    public static async Task<long> GetBalanceAsync(IMongoDatabase db, long userId) => (await GetAmountAsync(db, userId)).Amount;

    public static async Task<TStarsAmount> GetAmountAsync(IMongoDatabase db, long userId)
    {
        var doc = await db.GetCollection<StarsBalanceDocument>("star-balances")
            .Find(x => x.UserId == userId).FirstOrDefaultAsync();
        return new TStarsAmount { Amount = doc?.Balance ?? 0, Nanos = doc?.Nanos ?? 0 };
    }

    internal static async Task CreditSaleAsync(IMongoDatabase db, long botId, long amount, int nanos)
    {
        if (nanos == 0)
        {
            await AddBalanceAsync(db, botId, amount);
            return;
        }
        await WalletIndexes.EnsureAsync(db);
        var stages = new BsonDocument[]
        {
            new("$set", new BsonDocument("Nanos", new BsonDocument("$add", new BsonArray
                { new BsonDocument("$ifNull", new BsonArray { "$Nanos", 0 }), nanos }))),
            new("$set", new BsonDocument
            {
                { "Balance", new BsonDocument("$add", new BsonArray { new BsonDocument("$ifNull", new BsonArray { "$Balance", 0L }),
                    amount, new BsonDocument("$cond", new BsonArray { new BsonDocument("$gte", new BsonArray { "$Nanos", 1_000_000_000 }), 1L, 0L }) }) },
                { "Nanos", new BsonDocument("$mod", new BsonArray { "$Nanos", 1_000_000_000 }) }
            })
        };
        await db.GetCollection<BsonDocument>("star-balances").UpdateOneAsync(new BsonDocument("UserId", botId),
            Builders<BsonDocument>.Update.Pipeline(stages), new UpdateOptions { IsUpsert = true });
    }

    public static async Task<long> AddBalanceAsync(IMongoDatabase db, long userId, long delta)
    {
        await WalletIndexes.EnsureAsync(db);
        var col = db.GetCollection<StarsBalanceDocument>("star-balances");
        var result = await col.FindOneAndUpdateAsync(
            x => x.UserId == userId,
            Builders<StarsBalanceDocument>.Update.Inc(x => x.Balance, delta),
            new FindOneAndUpdateOptions<StarsBalanceDocument> { ReturnDocument = ReturnDocument.After, IsUpsert = true }
        );
        return result?.Balance ?? delta;
    }

    /// <summary>
    /// Atomically debits <paramref name="amount"/> only when the stored balance already covers it.
    /// The balance check and the decrement happen in a single conditional update, so two concurrent
    /// requests cannot both pass a prior read-then-write check and drive the balance negative (which
    /// would mint stars). Returns false when the balance is insufficient or the account has no row;
    /// the caller must then abort without crediting the counterparty.
    /// </summary>
    public static async Task<bool> TryDebitAsync(IMongoDatabase db, long userId, long amount)
    {
        if (amount <= 0)
        {
            return false;
        }

        var col = db.GetCollection<StarsBalanceDocument>("star-balances");
        var result = await col.FindOneAndUpdateAsync(
            x => x.UserId == userId && x.Balance >= amount,
            Builders<StarsBalanceDocument>.Update.Inc(x => x.Balance, -amount),
            new FindOneAndUpdateOptions<StarsBalanceDocument> { ReturnDocument = ReturnDocument.After }
        );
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

    /// <summary>Appends a row to the Stars ledger and returns its transaction id.</summary>
    /// <remarks>
    /// The id doubles as the <c>paymentCharge.provider_charge_id</c> a bot quotes back to
    /// <c>payments.refundStarsCharge</c>, so the charge and the ledger row always refer to the
    /// same record. See https://corefork.telegram.org/api/payments#6-refunds
    /// </remarks>
    public static async Task<string> AddTransactionAsync(IMongoDatabase db, long userId, long amount, bool gift = false,
        long? peerUserId = null, long? peerChannelId = null, string? title = null, bool stargiftUpgrade = false,
        bool stargiftAuctionBid = false, bool offer = false, string? stargiftSlug = null, int? premiumGiftMonths = null,
        int? starrefCommissionPermille = null, long? starrefPeerUserId = null, long? starrefPeerChannelId = null, long? starrefAmount = null,
        // Layer-223 flags wired into the transaction ledger so reaction sales,
        // resale flows, paid messages, drop-original-details, etc. surface the
        // correct boolean / int columns in starsTransaction on the client.
        bool pending = false, bool failed = false, bool refund = false, bool reaction = false,
        bool businessTransfer = false, bool stargiftResale = false, bool postsSearch = false,
        bool stargiftPrepaidUpgrade = false, bool stargiftDropOriginalDetails = false,
        bool phonegroupMessage = false, int? paidMessages = null, int? msgId = null, int? floodskipNumber = null,
        int? transactionDate = null, string? transactionUrl = null, string? description = null,
        TVector<IMessageMedia>? extendedMedia = null,
        // Shared id: both sides of one payment, and a refund of a charge, carry the same transaction id
        // (the refund row additionally has refund=true), so inputStarsTransaction{id, refund} finds them.
        string? transactionId = null, string? peerKind = null, string? subscriptionId = null,
        int? subscriptionPeriod = null, byte[]? botPayload = null, IWebDocument? photo = null,
        int? giveawayPostId = null, int? adsProceedsFromDate = null, int? adsProceedsToDate = null,
        int nanos = 0, long? grossStars = null)
    {
        transactionId ??= NewTransactionId();
        await db.GetCollection<StarsTransactionDocument>("star-transactions").InsertOneAsync(new StarsTransactionDocument
        {
            Id = Guid.NewGuid().ToString("N"),
            TransactionId = transactionId,
            PeerKind = peerKind,
            SubscriptionId = subscriptionId,
            SubscriptionPeriod = subscriptionPeriod,
            BotPayload = botPayload,
            Photo = photo?.ToBytes(),
            UserId = userId,
            Amount = amount,
            Nanos = nanos,
            GrossStars = grossStars,
            Date = DateTime.UtcNow.ToTimestamp(),
            Gift = gift,
            Refund = refund,
            PeerUserId = peerUserId,
            PeerChannelId = peerChannelId,
            Title = title,
            Description = description,
            StargiftUpgrade = stargiftUpgrade,
            StargiftAuctionBid = stargiftAuctionBid,
            Offer = offer,
            StargiftSlug = stargiftSlug,
            PremiumGiftMonths = premiumGiftMonths,
            StarrefCommissionPermille = starrefCommissionPermille,
            StarrefPeerUserId = starrefPeerUserId,
            StarrefPeerChannelId = starrefPeerChannelId,
            StarrefAmount = starrefAmount,
            Pending = pending,
            Failed = failed,
            Reaction = reaction,
            BusinessTransfer = businessTransfer,
            StargiftResale = stargiftResale,
            PostsSearch = postsSearch,
            StargiftPrepaidUpgrade = stargiftPrepaidUpgrade,
            StargiftDropOriginalDetails = stargiftDropOriginalDetails,
            PhonegroupMessage = phonegroupMessage,
            PaidMessages = paidMessages,
            FloodskipNumber = floodskipNumber,
            MsgId = msgId,
            GiveawayPostId = giveawayPostId,
            TransactionDate = transactionDate,
            TransactionUrl = transactionUrl,
            AdsProceedsFromDate = adsProceedsFromDate,
            AdsProceedsToDate = adsProceedsToDate,
            ExtendedMedia = extendedMedia?.Select(x => x.ToBytes()).ToList(),
        });

        return transactionId;
    }

    public static string NewTransactionId() => Guid.NewGuid().ToString("N");

    public static IStarsTransactionPeer BuildPeer(long? peerUserId, long? peerChannelId, string? peerKind) =>
        peerUserId.HasValue
            ? new TStarsTransactionPeer { Peer = new TPeerUser { UserId = peerUserId.Value } }
            : peerChannelId.HasValue
                ? new TStarsTransactionPeer { Peer = new TPeerChannel { ChannelId = peerChannelId.Value } }
                : peerKind switch
                {
                    StarsTransactionPeerKind.AppStore => new TStarsTransactionPeerAppStore(),
                    StarsTransactionPeerKind.PlayMarket => new TStarsTransactionPeerPlayMarket(),
                    StarsTransactionPeerKind.PremiumBot => new TStarsTransactionPeerPremiumBot(),
                    StarsTransactionPeerKind.Fragment => new TStarsTransactionPeerFragment(),
                    StarsTransactionPeerKind.Ads => new TStarsTransactionPeerAds(),
                    StarsTransactionPeerKind.Api => new TStarsTransactionPeerAPI(),
                    _ => new TStarsTransactionPeerUnsupported()
                };

    private static IWebDocument? ReadWebDocument(byte[]? bytes)
    {
        if (bytes is not { Length: > 0 })
        {
            return null;
        }

        var memory = new ReadOnlyMemory<byte>(bytes);
        return memory.Read<IWebDocument>();
    }

    public static TStarsTransaction BsonToTl(BsonDocument doc)
    {
        var transactionId = ReadBsonString(doc, "TransactionId")
            ?? (doc.TryGetValue("_id", out var idVal) ? idVal.ToString() : string.Empty)
            ?? string.Empty;

        var amount = ReadBsonLong(doc, "Amount");
        var date = (int)ReadBsonLong(doc, "Date");
        var gift = ReadBsonBool(doc, "Gift");
        var refund = ReadBsonBool(doc, "Refund");
        var title = ReadBsonString(doc, "Title");
        var stargiftUpgrade = ReadBsonBool(doc, "StargiftUpgrade");
        var stargiftAuctionBid = ReadBsonBool(doc, "StargiftAuctionBid");
        var offer = ReadBsonBool(doc, "Offer");
        var premiumGiftMonths = ReadBsonNullableInt(doc, "PremiumGiftMonths");

        var peerUserId = ReadBsonNullableLong(doc, "PeerUserId");
        var peerChannelId = ReadBsonNullableLong(doc, "PeerChannelId");

        IStarsTransactionPeer peer = BuildPeer(peerUserId, peerChannelId, ReadBsonString(doc, "PeerKind"));

        // Affiliate info (flags.17: starref_peer + starref_amount must be emitted as a pair)
        var starrefCommissionPermille = ReadBsonNullableInt(doc, "StarrefCommissionPermille");
        var starrefPeerUserId = ReadBsonNullableLong(doc, "StarrefPeerUserId");
        var starrefPeerChannelId = ReadBsonNullableLong(doc, "StarrefPeerChannelId");
        var starrefAmount = ReadBsonNullableLong(doc, "StarrefAmount");

        IPeer? starrefPeer = starrefPeerUserId.HasValue
            ? new TPeerUser { UserId = starrefPeerUserId.Value }
            : starrefPeerChannelId.HasValue
                ? new TPeerChannel { ChannelId = starrefPeerChannelId.Value }
                : null;
        var hasStarrefPair = starrefPeer != null && starrefAmount.HasValue;

        // flags.5: transaction_date + transaction_url must be emitted as a pair
        var transactionDate = ReadBsonNullableInt(doc, "TransactionDate");
        var transactionUrl = ReadBsonString(doc, "TransactionUrl");
        var hasTxCompletion = transactionDate.HasValue && !string.IsNullOrEmpty(transactionUrl);

        // flags.23: ads_proceeds_from_date + ads_proceeds_to_date must be emitted as a pair
        var adsFrom = ReadBsonNullableInt(doc, "AdsProceedsFromDate");
        var adsTo = ReadBsonNullableInt(doc, "AdsProceedsToDate");
        var hasAdsProceeds = adsFrom is > 0 && adsTo.HasValue && adsFrom.Value <= adsTo.Value;

        return new TStarsTransaction
        {
            Id = transactionId,
            Amount = new TStarsAmount { Amount = amount, Nanos = ReadBsonNullableInt(doc, "Nanos") ?? 0 },
            Date = date,
            Peer = peer,
            Gift = gift,
            Refund = refund,
            Title = title,
            Description = ReadBsonString(doc, "Description"),
            StargiftUpgrade = stargiftUpgrade,
            StargiftAuctionBid = stargiftAuctionBid,
            Offer = offer,
            PremiumGiftMonths = premiumGiftMonths,
            StarrefCommissionPermille = starrefCommissionPermille,
            StarrefPeer = hasStarrefPair ? starrefPeer : null,
            StarrefAmount = hasStarrefPair ? new TStarsAmount { Amount = starrefAmount!.Value } : null,
            Pending = ReadBsonBool(doc, "Pending"),
            Failed = ReadBsonBool(doc, "Failed"),
            Reaction = ReadBsonBool(doc, "Reaction"),
            BusinessTransfer = ReadBsonBool(doc, "BusinessTransfer"),
            StargiftResale = ReadBsonBool(doc, "StargiftResale"),
            PostsSearch = ReadBsonBool(doc, "PostsSearch"),
            StargiftPrepaidUpgrade = ReadBsonBool(doc, "StargiftPrepaidUpgrade"),
            StargiftDropOriginalDetails = ReadBsonBool(doc, "StargiftDropOriginalDetails"),
            PhonegroupMessage = ReadBsonBool(doc, "PhonegroupMessage"),
            PaidMessages = ReadBsonNullableInt(doc, "PaidMessages"),
            FloodskipNumber = ReadBsonNullableInt(doc, "FloodskipNumber"),
            MsgId = ReadBsonNullableInt(doc, "MsgId"),
            GiveawayPostId = ReadBsonNullableInt(doc, "GiveawayPostId"),
            ExtendedMedia = doc.Contains("ExtendedMedia") && doc["ExtendedMedia"].IsBsonArray
                ? new TVector<IMessageMedia>(doc["ExtendedMedia"].AsBsonArray.Select(x =>
                {
                    var memory = new ReadOnlyMemory<byte>(x.AsByteArray);
                    return memory.Read<IMessageMedia>();
                }).ToList())
                : null,
            TransactionDate = hasTxCompletion ? transactionDate : null,
            TransactionUrl = hasTxCompletion ? transactionUrl : null,
            AdsProceedsFromDate = hasAdsProceeds ? adsFrom : null,
            AdsProceedsToDate = hasAdsProceeds ? adsTo : null,
            SubscriptionPeriod = ReadBsonNullableInt(doc, "SubscriptionPeriod"),
            BotPayload = doc.Contains("BotPayload") && doc["BotPayload"].IsBsonBinaryData ? new ReadOnlyMemory<byte>(doc["BotPayload"].AsByteArray) : (ReadOnlyMemory<byte>?)null,
            Photo = ReadWebDocument(doc.Contains("Photo") && doc["Photo"].IsBsonBinaryData ? doc["Photo"].AsByteArray : null),
        };
    }

    /// <summary>
    /// Hydrates the embedded <c>Stargift</c> field of each transaction by
    /// looking up the unique gift document referenced by <c>StargiftSlug</c>.
    /// One batched query covers every gift transaction in the page.
    /// </summary>
    public static async Task HydrateGiftsAsync(IMongoDatabase db, IList<TStarsTransaction> transactions, IList<string?> slugs)
    {
        var distinct = slugs.Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).Distinct().ToList();
        var uniqueCol = db.GetCollection<UniqueStarGiftDocument>("unique-star-gifts");
        var docs = distinct.Count == 0
            ? []
            : await uniqueCol
                .Find(Builders<UniqueStarGiftDocument>.Filter.In(d => d.Slug, distinct))
                .ToListAsync();
        var giftMap = docs.ToDictionary(d => d.Slug, d => (MyTelegram.Schema.IStarGift)UniqueStarGiftHelper.ToTl(d));
        for (int i = 0; i < transactions.Count; i++)
        {
            var slug = slugs[i];
            if (!string.IsNullOrEmpty(slug) && giftMap.TryGetValue(slug!, out var gift))
            {
                transactions[i].Stargift = gift;
            }
            else
            {
                transactions[i].StargiftUpgrade = false;
                transactions[i].StargiftResale = false;
                transactions[i].StargiftPrepaidUpgrade = false;
                transactions[i].StargiftDropOriginalDetails = false;
                transactions[i].StargiftAuctionBid = false;
                transactions[i].Offer = false;
            }
        }
    }

    public static TStarsTransaction ToTl(StarsTransactionDocument doc)
    {
        IStarsTransactionPeer peer = BuildPeer(doc.PeerUserId, doc.PeerChannelId, doc.PeerKind);

        IPeer? starrefPeer = doc.StarrefPeerUserId.HasValue
            ? new TPeerUser { UserId = doc.StarrefPeerUserId.Value }
            : doc.StarrefPeerChannelId.HasValue
                ? new TPeerChannel { ChannelId = doc.StarrefPeerChannelId.Value }
                : null;
        var hasStarrefPair = starrefPeer != null && doc.StarrefAmount.HasValue;
        var hasTxCompletion = doc.TransactionDate.HasValue && !string.IsNullOrEmpty(doc.TransactionUrl);
        var hasAdsProceeds = doc.AdsProceedsFromDate is > 0
            && doc.AdsProceedsToDate.HasValue
            && doc.AdsProceedsFromDate.Value <= doc.AdsProceedsToDate.Value;

        return new TStarsTransaction
        {
            Id = doc.TransactionId,
            Amount = new TStarsAmount { Amount = doc.Amount, Nanos = doc.Nanos },
            Date = doc.Date,
            Peer = peer,
            Gift = doc.Gift,
            Refund = doc.Refund,
            Title = doc.Title,
            Description = doc.Description,
            StargiftUpgrade = doc.StargiftUpgrade,
            StargiftAuctionBid = doc.StargiftAuctionBid,
            Offer = doc.Offer,
            PremiumGiftMonths = doc.PremiumGiftMonths,
            StarrefCommissionPermille = doc.StarrefCommissionPermille,
            StarrefPeer = hasStarrefPair ? starrefPeer : null,
            StarrefAmount = hasStarrefPair ? new TStarsAmount { Amount = doc.StarrefAmount!.Value } : null,
            Pending = doc.Pending,
            Failed = doc.Failed,
            Reaction = doc.Reaction,
            BusinessTransfer = doc.BusinessTransfer,
            StargiftResale = doc.StargiftResale,
            PostsSearch = doc.PostsSearch,
            StargiftPrepaidUpgrade = doc.StargiftPrepaidUpgrade,
            StargiftDropOriginalDetails = doc.StargiftDropOriginalDetails,
            PhonegroupMessage = doc.PhonegroupMessage,
            PaidMessages = doc.PaidMessages,
            FloodskipNumber = doc.FloodskipNumber,
            MsgId = doc.MsgId,
            GiveawayPostId = doc.GiveawayPostId,
            ExtendedMedia = doc.ExtendedMedia?.Count > 0
                ? new TVector<IMessageMedia>(doc.ExtendedMedia.Select(x =>
                {
                    var memory = new ReadOnlyMemory<byte>(x);
                    return memory.Read<IMessageMedia>();
                }).ToList())
                : null,
            TransactionDate = hasTxCompletion ? doc.TransactionDate : null,
            TransactionUrl = hasTxCompletion ? doc.TransactionUrl : null,
            AdsProceedsFromDate = hasAdsProceeds ? doc.AdsProceedsFromDate : null,
            AdsProceedsToDate = hasAdsProceeds ? doc.AdsProceedsToDate : null,
            SubscriptionPeriod = doc.SubscriptionPeriod,
            BotPayload = doc.BotPayload is { } botPayload ? new ReadOnlyMemory<byte>(botPayload) : (ReadOnlyMemory<byte>?)null,
            Photo = ReadWebDocument(doc.Photo),
        };
    }
}
