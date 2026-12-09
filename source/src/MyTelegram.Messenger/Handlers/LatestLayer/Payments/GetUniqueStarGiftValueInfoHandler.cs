using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Information about the value of a collectible gift, supporting both Stars (<c>XTR</c>) and
/// TON (<c>TON</c>) resale prices and computing real <c>AveragePrice</c>, <c>LastSaleDate</c>,
/// <c>LastSalePrice</c>, <c>FloorPrice</c>, and <c>ListedCount</c> from resale/transaction history.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getUniqueStarGiftValueInfo"/> </c></para>
/// </summary>
internal sealed class GetUniqueStarGiftValueInfoHandler(IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<RequestGetUniqueStarGiftValueInfo, IUniqueStarGiftValueInfo>
{
    protected override async Task<IUniqueStarGiftValueInfo> HandleCoreAsync(
        IRequestInput input,
        RequestGetUniqueStarGiftValueInfo obj)
    {
        var uniqueCol = mongoDatabase.GetCollection<UniqueStarGiftDocument>("unique-star-gifts");
        var doc = await uniqueCol.Find(d => d.Slug == obj.Slug).FirstOrDefaultAsync();
        if (doc == null)
        {
            RpcErrors.RpcErrors400.StargiftSlugInvalid.ThrowRpcError();
            return null!;
        }

        var gift = await mongoDatabase.GetCollection<StarGiftDocument>("star-gifts")
            .Find(d => d.GiftId == doc.GiftId)
            .FirstOrDefaultAsync();

        var initialStars = doc.InitialSaleStars > 0 ? doc.InitialSaleStars : (gift?.Stars ?? 0);

        // Load all non-burned collectibles of the same gift type in one batched query.
        var sameTypeDocs = await uniqueCol
            .Find(d => d.GiftId == doc.GiftId && !d.Burned)
            .ToListAsync();

        var sameTypeSlugs = sameTypeDocs.Select(d => d.Slug).Where(s => !string.IsNullOrEmpty(s)).Distinct().ToList();

        // Query resale transactions in both Stars and TON ledgers for all collectibles of this type.
        var starSales = await QueryResaleSalesAsync("star-transactions", sameTypeSlugs);
        var tonSales = await QueryResaleSalesAsync(TonBalanceHelper.TransactionCollection, sameTypeSlugs);

        var thisSlugStarSale = starSales
            .Where(s => string.Equals(s.Slug, doc.Slug, StringComparison.Ordinal))
            .OrderByDescending(s => s.Date)
            .FirstOrDefault();
        var thisSlugTonSale = tonSales
            .Where(s => string.Equals(s.Slug, doc.Slug, StringComparison.Ordinal))
            .OrderByDescending(s => s.Date)
            .FirstOrDefault();

        // Decide whether to report in TON or XTR:
        // Use TON when this collectible is priced in TON (without Stars listing), or its latest sale was in TON,
        // or the market for this gift type only has TON listings/sales.
        var useTon = doc.ResaleTonOnly ||
                     (doc.ResellTon > 0 && doc.ResellStars <= 0) ||
                     (thisSlugTonSale != null && (thisSlugStarSale == null || thisSlugTonSale.Date >= thisSlugStarSale.Date) && doc.ResellStars <= 0) ||
                     (doc.LastResaleTon is > 0 && doc.LastResaleStars is not > 0 && doc.ResellStars <= 0 && thisSlugStarSale == null) ||
                     (sameTypeDocs.All(d => d.ResellStars <= 0) && sameTypeDocs.Any(d => d.ResellTon > 0) && starSales.Count == 0);

        var listedCount = sameTypeDocs.Count(d => d.ResellStars > 0 || d.ResellTon > 0);

        long? floorPrice;
        long? averagePrice;
        int? lastSaleDate = null;
        long? lastSalePrice = null;
        long currentListedPrice;

        if (useTon)
        {
            var tonListed = sameTypeDocs.Where(d => d.ResellTon > 0).Select(d => d.ResellTon).ToList();
            floorPrice = tonListed.Count > 0 ? tonListed.Min() : null;
            currentListedPrice = doc.ResellTon;

            if (thisSlugTonSale != null)
            {
                lastSaleDate = thisSlugTonSale.Date;
                lastSalePrice = thisSlugTonSale.Price;
            }
            else if (doc.LastResaleTon is > 0)
            {
                lastSaleDate = doc.ResaleListedAt > 0 ? doc.ResaleListedAt : doc.Date;
                lastSalePrice = doc.LastResaleTon.Value;
            }

            if (tonSales.Count > 0)
            {
                averagePrice = (long)Math.Round(tonSales.Average(s => (double)s.Price));
            }
            else
            {
                var docLastTons = sameTypeDocs.Where(d => d.LastResaleTon is > 0).Select(d => d.LastResaleTon!.Value).ToList();
                averagePrice = docLastTons.Count > 0 ? (long)Math.Round(docLastTons.Average(p => (double)p)) : null;
            }
        }
        else
        {
            var starListed = sameTypeDocs.Where(d => d.ResellStars > 0).Select(d => d.ResellStars).ToList();
            floorPrice = starListed.Count > 0 ? starListed.Min() : null;
            currentListedPrice = doc.ResellStars;

            if (thisSlugStarSale != null)
            {
                lastSaleDate = thisSlugStarSale.Date;
                lastSalePrice = thisSlugStarSale.Price;
            }
            else if (doc.LastResaleStars is > 0)
            {
                lastSaleDate = doc.ResaleListedAt > 0 ? doc.ResaleListedAt : doc.Date;
                lastSalePrice = doc.LastResaleStars.Value;
            }

            if (starSales.Count > 0)
            {
                averagePrice = (long)Math.Round(starSales.Average(s => (double)s.Price));
            }
            else
            {
                var docLastStars = sameTypeDocs.Where(d => d.LastResaleStars is > 0).Select(d => d.LastResaleStars!.Value).ToList();
                averagePrice = docLastStars.Count > 0 ? (long)Math.Round(docLastStars.Average(p => (double)p)) : null;
            }
        }

        // Enforce paired flag bit 0 invariant: LastSaleDate and LastSalePrice must both be set or both null.
        if (!lastSaleDate.HasValue || !lastSalePrice.HasValue || lastSalePrice.Value <= 0)
        {
            lastSaleDate = null;
            lastSalePrice = null;
        }

        bool valueIsAverage;
        long value;
        if (lastSalePrice.HasValue)
        {
            value = lastSalePrice.Value;
            valueIsAverage = false;
        }
        else if (averagePrice.HasValue)
        {
            value = averagePrice.Value;
            valueIsAverage = true;
        }
        else if (currentListedPrice > 0)
        {
            value = currentListedPrice;
            valueIsAverage = false;
        }
        else
        {
            value = initialStars;
            valueIsAverage = false;
        }

        return new TUniqueStarGiftValueInfo
        {
            Currency = useTon ? "TON" : "XTR",
            Value = value,
            ValueIsAverage = valueIsAverage,
            InitialSaleDate = doc.Date,
            InitialSaleStars = initialStars,
            InitialSalePrice = initialStars,
            LastSaleDate = lastSaleDate,
            LastSalePrice = lastSalePrice,
            ListedCount = listedCount > 0 ? listedCount : null,
            FloorPrice = floorPrice is > 0 ? floorPrice : null,
            AveragePrice = averagePrice is > 0 ? averagePrice : null
        };
    }

    private sealed record ResaleSaleRecord(string TransactionId, string Slug, int Date, long Price);

    private async Task<List<ResaleSaleRecord>> QueryResaleSalesAsync(string collectionName, List<string> slugs)
    {
        if (slugs.Count == 0)
        {
            return [];
        }

        var docs = await mongoDatabase.GetCollection<BsonDocument>(collectionName)
            .Find(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("StargiftResale", true),
                Builders<BsonDocument>.Filter.Ne("Refund", true),
                Builders<BsonDocument>.Filter.In("StargiftSlug", slugs)))
            .ToListAsync();

        // Deduplicate paired buyer/seller legs by TransactionId, preferring the buyer's negative leg
        // (whose magnitude is the gross sale price before platform commission).
        var byTx = new Dictionary<string, (ResaleSaleRecord Record, bool IsBuyerLeg)>(StringComparer.Ordinal);
        foreach (var d in docs)
        {
            var slug = StarsBalanceHelper.ReadBsonString(d, "StargiftSlug");
            if (string.IsNullOrEmpty(slug))
            {
                continue;
            }

            var rawAmount = StarsBalanceHelper.ReadBsonLong(d, "Amount");
            var absPrice = Math.Abs(rawAmount);
            if (absPrice <= 0)
            {
                continue;
            }

            var date = (int)StarsBalanceHelper.ReadBsonLong(d, "Date");
            var txId = StarsBalanceHelper.ReadBsonString(d, "TransactionId")
                ?? (d.TryGetValue("_id", out var idVal) ? idVal.ToString() : Guid.NewGuid().ToString("N"))!;
            var isBuyerLeg = rawAmount < 0;

            if (!byTx.TryGetValue(txId, out var existing) || (isBuyerLeg && !existing.IsBuyerLeg))
            {
                byTx[txId] = (new ResaleSaleRecord(txId, slug, date, absPrice), isBuyerLeg);
            }
        }

        return byTx.Values.Select(v => v.Record).ToList();
    }
}
