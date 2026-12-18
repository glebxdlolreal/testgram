using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.Auth;
using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Services.Recovery;

/// <summary>Offline only, with all writers stopped. A batch covers the entire private
/// paid-message history for one ordered pair. No arbitrary wallet amounts are accepted.</summary>
public sealed class PaidMessageRecovery(IMongoDatabase database)
{
    private const string Revenue = "paid_messages_revenue";
    private const string Ledger = "star-transactions";
    private const string Wallets = "star-balances";
    private const string Journal = "incident-paid-message-recovery";
    private readonly IMongoDatabase _db = database.WithWriteConcern(WriteConcern.WMajority.With(journal: true));

    public sealed record Case(long Sender, long Receiver, long[] OutboxEventIds, string Evidence, int RefundDate);
    public sealed record Report(string Digest, int Messages, long Amount, long SenderBefore, long ReceiverBefore,
        long SenderAfter, long ReceiverAfter, int PendingWrites, bool Verified);

    private static string Hash(BsonDocument doc) => Convert.ToHexString(SHA256.HashData(doc.ToBson()));
    private static long Number(BsonDocument doc, string field) =>
        AuthKeyHistory.TryReadLong(doc, field, out var number) ? number : throw new InvalidDataException(field);

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }

    private async Task<List<BsonDocument>> Rows(string name, FilterDefinition<BsonDocument> filter) =>
        await _db.GetCollection<BsonDocument>(name).Find(filter).SortBy(x => x["_id"]).ToListAsync();

    public async Task<Report> RunAsync(Case request, string mode, string? approvedDigest = null, string? attestation = null)
    {
        Require(mode is "apply" or "dry-run" or "verify", "Unknown mode");
        var (sender, receiver, ids, evidence, date) = request;
        Require(sender > 0 && receiver > 0 && sender != receiver && ids is { Length: > 0 and <= 1000 } &&
            ids.All(x => x > 0) && ids.Distinct().Count() == ids.Length && !string.IsNullOrWhiteSpace(evidence)
            && date <= DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "Invalid case");
        var key = $"private:{sender}:{receiver}";
        var journal = _db.GetCollection<BsonDocument>(Journal);
        var record = await journal.Find(new BsonDocument("_id", key)).SingleOrDefaultAsync();
        var plan = record?["Plan"].AsBsonDocument;
        var f = Builders<BsonDocument>.Filter;
        var events = await Rows("eventflow.events", f.In("_id", ids));
        Require(events.Count == ids.Length, "Missing outbox evidence");
        var messages = new List<(long Amount, long Date)>();
        foreach (var row in events)
        {
            var data = BsonDocument.Parse(row["Data"].AsString);
            var item = data["OutboxMessageItem"].AsBsonDocument;
            var to = item["ToPeer"].AsBsonDocument;
            Require(BsonDocument.Parse(row["Metadata"].AsString)["event_name"] == "OutboxMessageCreatedEvent" &&
                Number(data["RequestInfo"].AsBsonDocument, "UserId") == sender &&
                Number(item, "SenderUserId") == sender && Number(item["OwnerPeer"].AsBsonDocument, "PeerId") == sender &&
                Number(to, "PeerId") == receiver && Number(to, "PeerType") == (int)PeerType.User &&
                item["IsOut"].AsBoolean, "Wrong outbox event");
            messages.Add((Number(item, "PaidMessageStars"), Number(item, "Date")));
        }

        var revenue = await Rows(Revenue, f.Eq("SenderUserId", sender) & f.Eq("ReceiverUserId", receiver)
            & f.Eq("ParentPeerId", BsonNull.Value));
        var ledger = await Rows(Ledger, f.Gt("PaidMessages", 0) &
            ((f.Eq("UserId", sender) & f.Eq("PeerUserId", receiver)) |
             (f.Eq("UserId", receiver) & f.Eq("PeerUserId", sender))));
        var charges = ledger.Where(x => !x.GetValue("Refund", false).AsBoolean).ToList();
        var original = plan?["Revenue"].AsBsonArray.Select(x => x.AsBsonDocument).ToList() ?? revenue;
        Require(original.Count == ids.Length && original.All(r => !r["Refunded"].AsBoolean &&
            Number(r, "StarsAmount") > 0 && Number(r, "Date") <= date), "Incomplete batch or previous refund");
        var amounts = original.Select(r => (Amount: Number(r, "StarsAmount"), Date: Number(r, "Date"))).Order().ToArray();
        var total = amounts.Sum(x => x.Amount);
        Require(charges.Count == 2 * amounts.Length && charges.All(x => !x.GetValue("Pending", false).AsBoolean &&
            !x.GetValue("Failed", false).AsBoolean && x.GetValue("RefundedAt", BsonNull.Value).IsBsonNull &&
            Number(x, "PaidMessages") > 0 && (!x.Contains("Nanos") || Number(x, "Nanos") == 0) &&
            x.GetValue("GrossStars", BsonNull.Value).IsBsonNull && x.GetValue("StarrefAmount", BsonNull.Value).IsBsonNull),
            "Unmatched charge, fee or refund");
        // The historic handler generates distinct transaction IDs and writes revenue last.
        // Crossing a second boundary is possible. Never select just part of a burst.
        Match(messages, 0, 2);
        Match(charges.Where(x => Number(x, "UserId") == sender).Select(x => (checked(-Number(x, "Amount")), Number(x, "Date"))), -2, 0);
        Match(charges.Where(x => Number(x, "UserId") == receiver).Select(x => (Number(x, "Amount"), Number(x, "Date"))), -2, 0);
        void Match(IEnumerable<(long Amount, long Date)> items, int min, int max)
        {
            var ordered = items.Order().ToArray();
            Require(ordered.Length == amounts.Length && ordered.Zip(amounts).All(p =>
                p.First.Amount == p.Second.Amount && checked(p.First.Date - p.Second.Date) >= min &&
                p.First.Date - p.Second.Date <= max), "Inconsistent evidence");
        }

        var wallets = await Rows(Wallets, f.In("UserId", new[] { sender, receiver }));
        Require(wallets.Count == 2, "Missing or duplicate wallet");
        var initial = plan?["Wallets"].AsBsonArray.Select(x => x.AsBsonDocument).ToList() ?? wallets;
        var candidate = new BsonDocument
        {
            { "Sender", sender }, { "Receiver", receiver }, { "Evidence", evidence }, { "Date", date },
            { "Events", new BsonArray(events.Select(x => new BsonDocument { { "Id", x["_id"] }, { "Hash", Hash(x) } })) },
            { "Charges", new BsonArray(charges.Select(x => new BsonDocument { { "Id", x["_id"] }, { "Hash", Hash(x) } })) },
            { "Revenue", new BsonArray(original) }, { "Wallets", new BsonArray(initial) }
        };
        var digest = Hash(candidate);
        Require(plan == null || (Hash(plan) == digest && record!["Digest"] == digest), "Case changed since preparation");
        var txId = digest[..32].ToLowerInvariant();
        var refunds = ledger.Except(charges).ToList();
        var expectedRefunds = new[] { Refund(receiver, sender, -total, "debit"), Refund(sender, receiver, total, "credit") };
        BsonDocument Refund(long user, long peer, long amount, string leg) => new StarsTransactionDocument
        {
            Id = $"incident-{txId}-{leg}", TransactionId = txId, Refund = true, UserId = user,
            PeerUserId = peer, Amount = amount, PaidMessages = ids.Length, Date = date
        }.ToBsonDocument();
        Require(refunds.All(x => expectedRefunds.Contains(x)) && revenue.Count == original.Count,
            "Prior refund or changed revenue");
        var operations = new List<Func<Task>>();
        var pending = false;
        void Step(bool done, Func<Task> apply)
        {
            Require(!(done && (pending || record == null)), "Unexpected write order");
            if (done) return;
            pending = true;
            operations.Add(apply);
        }
        var complete = record?["Complete"].AsBoolean == true;
        async Task<long> Wallet(long user, long delta)
        {
            var before = initial.Single(x => Number(x, "UserId") == user);
            var current = wallets.Single(x => Number(x, "UserId") == user);
            var balance = Number(before, "Balance");
            var after = before.DeepClone().AsBsonDocument;
            Require(balance >= 0 && checked(balance + delta) >= 0, "Insufficient balance");
            after["Balance"] = balance + delta;
            if (!after.Contains("RecoveryReceipts")) after["RecoveryReceipts"] = new BsonArray();
            var receipts = after["RecoveryReceipts"].AsBsonArray;
            Require(!receipts.Contains(digest), "Pre-existing receipt");
            receipts.Add(digest);
            // Several victims can share a receiver. Verify the exact chain of later
            // completed recoveries, never treating an unexplained balance as a match.
            if (complete && current.GetValue("RecoveryReceipts", BsonNull.Value) is BsonArray chain &&
                chain.Count > receipts.Count)
            {
                var later = chain.Skip(receipts.Count).Select(x => x.AsString).ToArray();
                var entries = (await Rows(Journal, f.In("Digest", later) & f.Eq("Complete", true)))
                    .ToDictionary(x => x["Digest"].AsString, x => x["Plan"].AsBsonDocument);
                foreach (var hash in later)
                {
                    Require(entries.ContainsKey(hash) && Hash(entries[hash]) == hash, "Missing later recovery");
                    var next = entries[hash];
                    Require(next["Wallets"].AsBsonArray.Contains(after), "Broken balance chain");
                    var value = next["Revenue"].AsBsonArray.Sum(x => Number(x.AsBsonDocument, "StarsAmount"));
                    Require(Number(next, "Sender") == user || Number(next, "Receiver") == user, "Unrelated recovery");
                    after["Balance"] = checked(Number(after, "Balance") + (Number(next, "Sender") == user ? value : -value));
                    receipts.Add(hash);
                }
            }
            Require(current.Equals(before) || current.Equals(after), "Wallet changed");
            Step(current.Equals(after), async () =>
                Require(await StarsBalanceHelper.ApplyRecoveryDeltaAsync(_db, before, delta, digest), "Wallet conflict"));
            return balance;
        }
        var receiverBefore = await Wallet(receiver, -total);
        var senderBefore = await Wallet(sender, total);
        foreach (var refund in expectedRefunds)
            Step(refunds.Contains(refund), () => _db.GetCollection<BsonDocument>(Ledger).InsertOneAsync(refund));

        foreach (var (before, current) in original.Zip(revenue))
        {
            var after = before.DeepClone().AsBsonDocument;
            after["Refunded"] = true;
            after["RecoveryReceipt"] = digest;
            Require(current.Equals(before) || current.Equals(after), "Revenue changed");
            Step(current.Equals(after), async () =>
            {
                var filter = f.Eq("_id", before["_id"]) & new BsonDocument("$expr",
                    new BsonDocument("$eq", new BsonArray { "$$ROOT", new BsonDocument("$literal", before) }));
                var result = await _db.GetCollection<BsonDocument>(Revenue).ReplaceOneAsync(filter, after);
                Require(result.ModifiedCount == 1, "Revenue conflict");
            });
        }

        Require(!complete || !pending, "Completed journal does not match state");
        var report = new Report(digest, ids.Length, total, senderBefore, receiverBefore, senderBefore + total,
            receiverBefore - total, operations.Count + (record == null ? 1 : 0) + (complete ? 0 : 1), complete);
        if (mode == "dry-run") return report;
        Require(approvedDigest == digest, "Review the dry-run digest first");
        if (mode == "verify" || complete)
        {
            Require(complete, "Incomplete recovery");
            return report;
        }
        Require(!string.IsNullOrWhiteSpace(attestation), "Missing confirmation of attribution and quiescence");
        if (record == null)
            await journal.InsertOneAsync(new BsonDocument
            {
                { "_id", key }, { "Digest", digest }, { "Plan", candidate },
                { "Attestation", attestation }, { "Complete", false }
            });
        foreach (var op in operations) await op();
        await journal.UpdateOneAsync(f.Eq("_id", key) & f.Eq("Digest", digest) & f.Eq("Complete", false),
            Builders<BsonDocument>.Update.Set("Complete", true));
        return await RunAsync(request, "verify", digest);
    }
}
