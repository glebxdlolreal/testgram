using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;

namespace MyTelegram.Messenger.Services.Recovery;

/// <summary>Single-operator maintenance with writers stopped. One complete channel purchase, no fees.</summary>
public sealed class PaidMediaRecovery(IMongoDatabase database)
{
    public sealed record Case(string TransactionId, long Buyer, long Channel, int Post, int RefundDate,
        string Evidence, string Classification);
    public sealed record Report(string Digest, long Amount, long BuyerBefore, long BuyerAfter,
        long ChannelBefore, long ChannelAfter, int PendingWrites, bool Verified);

    private const string Sales = ChannelRevenueHelper.TransactionCollection;
    private const string Channels = ChannelRevenueHelper.BalanceCollection;
    private const string Purchases = "star-transactions";
    private const string Buyers = "star-balances";
    private const string Media = "paid-media";
    private readonly IMongoDatabase _db = database.WithWriteConcern(WriteConcern.WMajority.With(journal: true));
    private static readonly FilterDefinitionBuilder<BsonDocument> F = Builders<BsonDocument>.Filter;

    private static void Check(bool valid, string error)
    {
        if (!valid) throw new InvalidDataException(error);
    }

    private static long Num(BsonDocument doc, string field) => doc[field] switch
    {
        BsonInt32 i => i.Value, BsonInt64 l => l.Value,
        _ => throw new InvalidDataException("Non-integral amount or identifier")
    };

    private IMongoCollection<BsonDocument> Collection(string name) => _db.GetCollection<BsonDocument>(name);

    private static FilterDefinition<BsonDocument> Exact(BsonDocument before) =>
        F.Eq("_id", before["_id"]) & new BsonDocument("$expr",
            new BsonDocument("$eq", new BsonArray { "$$ROOT", new BsonDocument("$literal", before) }));

    public async Task<Report> RunAsync(Case request, string mode, string? approved, string? attestation)
    {
        var (tx, buyer, channel, post, date, evidence, classification) = request;
        Check(Guid.TryParseExact(tx, "N", out _) && buyer > 0 && channel > 0 && post > 0 &&
            date <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() && !string.IsNullOrWhiteSpace(evidence) &&
            classification is "confirmed" or "suspected" or "operator-approved" && mode is "dry-run" or "apply" or "verify", "Invalid case");
        var journal = Collection("incident-paid-media-recovery");
        var entry = await journal.Find(F.Eq("_id", tx)).SingleOrDefaultAsync();
        var prior = entry?["Plan"].AsBsonDocument;
        var complete = entry?["Complete"].AsBoolean == true;

        async Task<(BsonDocument Charge, BsonDocument? Refund)> Leg(string name, FilterDefinition<BsonDocument> pair)
        {
            var rows = await Collection(name).Find(F.Eq("TransactionId", tx) | (pair & F.Eq("MsgId", post)))
                .Limit(3).ToListAsync();
            Check(rows.Count is 1 or 2 && rows.All(d => d["TransactionId"] == tx), "Other transaction for this post");
            var bill = rows.Single(d => !d["Refund"].AsBoolean);
            Check(Num(bill, "MsgId") == post && bill["ExtendedMedia"].AsBsonArray.Count > 0 &&
                  Num(bill, "Date") < date && bill.All(e => e.Value.IsBsonNull || e.Value == false ||
                      e.Value.IsNumeric && e.Value.ToDecimal() == 0 ||
                      e.Name is "_id" or "TransactionId" or "Amount" or "Date" or "MsgId" or "ExtendedMedia" ||
                      (name == Sales ? e.Name is "SourceUserId" or "Currency" or "PeerId" :
                                       e.Name is "UserId" or "PeerChannelId")), "Unsupported charge or fees");
            return (bill, rows.SingleOrDefault(d => d["Refund"].AsBoolean));
        }

        var (purchase, refund) = await Leg(Purchases, F.Eq("UserId", buyer) & F.Eq("PeerChannelId", channel));
        var (sale, reversal) = await Leg(Sales, F.Eq("PeerId", channel) & F.Eq("SourceUserId", buyer));
        var amount = Num(sale, "Amount");
        Check(amount > 0 && Num(purchase, "Amount") == -amount && Num(purchase, "UserId") == buyer &&
              Num(purchase, "PeerChannelId") == channel && Num(sale, "PeerId") == channel &&
              Num(sale, "SourceUserId") == buyer && sale["Currency"] == ChannelRevenueHelper.StarsCurrency &&
              sale["ExtendedMedia"].Equals(purchase["ExtendedMedia"]) && sale["Date"].Equals(purchase["Date"]),
              "Mismatched ledger legs");

        var media = await Collection(Media).Find(F.Eq("ChannelId", channel) & F.Eq("MsgId", post)).SingleAsync();
        var wallet = await Collection(Buyers).Find(F.Eq("UserId", buyer)).SingleAsync();
        var revenue = await Collection(Channels).Find(F.Eq("PeerId", channel) & F.Eq("Currency", "stars")).SingleAsync();
        var original = prior?["Media"].AsBsonDocument ?? media;
        var userBefore = prior?["Wallet"].AsBsonDocument ?? wallet;
        var channelBefore = prior?["Revenue"].AsBsonDocument ?? revenue;
        var claim = original["BuyerUserIds"].AsBsonArray;
        Check(original["_id"] == $"{channel}-{post}" && Num(original, "OwnerPeerId") == channel &&
              Num(original, "StarsAmount") == amount && Num(original, "Date") <= Num(purchase, "Date") &&
              claim.Count(i => i.ToInt64() == buyer) == 1, "Missing or ambiguous purchase");
        var candidate = new BsonDocument
        {
            { "TransactionId", tx }, { "Evidence", evidence }, { "Date", date }, { "Classification", classification },
            { "Purchase", purchase }, { "Sale", sale }, { "Wallet", userBefore },
            { "Revenue", channelBefore }, { "Media", original }
        };
        var digest = Convert.ToHexString(SHA256.HashData(candidate.ToBson()));
        Check(entry == null || (prior!.Equals(candidate) && entry["Digest"] == digest), "Journal conflict");
        var steps = new List<Func<Task>>();
        void Step(bool done, Func<Task> write)
        {
            if (!done) steps.Add(write);
            else Check(entry != null && steps.Count == 0, "Unexplained write");
        }

        long Balance(BsonDocument before, BsonDocument current, string field, long delta)
        {
            var start = Num(before, field);
            Check(start >= 0 && checked(start + delta) >= 0, "Insufficient balance");
            var after = before.DeepClone().AsBsonDocument;
            after[field] = start + delta;
            if (!after.Contains("RecoveryReceipts")) after["RecoveryReceipts"] = new BsonArray();
            var receipts = after["RecoveryReceipts"].AsBsonArray;
            Check(!receipts.Contains(digest), "Duplicate receipt");
            receipts.Add(digest);
            Check(current.Equals(before) || current.Equals(after), "Wallet changed");
            Step(current.Equals(after), async () =>
            {
                if (delta > 0)
                    Check(await StarsBalanceHelper.ApplyRecoveryDeltaAsync(_db, before, delta, digest), "Credit conflict");
                else
                {
                    // Like ChannelRevenueHelper.DebitAsync, preserve lifetime revenue. Journal the ledger separately.
                    var result = await Collection(Channels).UpdateOneAsync(Exact(before) & F.Gte(field, amount),
                        Builders<BsonDocument>.Update.Inc(field, delta).AddToSet("RecoveryReceipts", digest));
                    Check(result.ModifiedCount == 1, "Channel debit conflict");
                }
            });
            return start;
        }

        var sellerStart = Balance(channelBefore, revenue, "CurrentBalance", -amount);
        var buyerStart = Balance(userBefore, wallet, "Balance", amount);
        void Refund(string name, BsonDocument originalLeg, BsonDocument? current)
        {
            var expected = originalLeg.DeepClone().AsBsonDocument;
            expected["_id"] = "incident-media-" + tx;
            expected["Refund"] = true;
            expected["Amount"] = -Num(originalLeg, "Amount");
            expected["Date"] = date;
            Check(current == null || current.Equals(expected), "Conflicting refund");
            Step(current != null, () => Collection(name).InsertOneAsync(expected));
        }
        Refund(Sales, sale, reversal);
        Refund(Purchases, purchase, refund);
        var released = original.DeepClone().AsBsonDocument;
        released["BuyerUserIds"] = new BsonArray(claim.Where(i => i.ToInt64() != buyer));
        Check(media.Equals(original) || media.Equals(released), "Buyer list changed");
        Step(media.Equals(released), async () =>
        {
            var result = await Collection(Media).ReplaceOneAsync(Exact(original), released);
            Check(result.ModifiedCount == 1, "Purchase release conflict");
        });
        Check(!complete || steps.Count == 0, "Completed case drifted");
        var report = new Report(digest, amount, buyerStart, buyerStart + amount, sellerStart, sellerStart - amount,
            steps.Count + (entry == null ? 1 : 0) + (complete ? 0 : 1), complete);
        if (mode == "dry-run") return report;
        Check(digest == approved && (classification is "confirmed" or "operator-approved"), "Review and confirm the case first");
        if (mode == "verify" || complete)
        {
            Check(complete, "Recovery incomplete");
            return report;
        }
        Check(!string.IsNullOrWhiteSpace(attestation) &&
              (classification != "operator-approved" || attestation.StartsWith("operator-approved:", StringComparison.Ordinal)),
            "Attribution and writer freeze required");
        if (entry == null)
            await journal.InsertOneAsync(new BsonDocument
            {
                { "_id", tx }, { "Digest", digest }, { "Plan", candidate },
                { "Attestation", attestation }, { "Complete", false }
            });
        foreach (var step in steps) await step();
        await journal.UpdateOneAsync(F.Eq("_id", tx) & F.Eq("Digest", digest) & F.Eq("Complete", false),
            Builders<BsonDocument>.Update.Set("Complete", true));
        return await RunAsync(request, "verify", digest, null);
    }
}
