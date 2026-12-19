using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Messaging;
using System.Security.Cryptography;

namespace MyTelegram.Messenger.CommandServer.Maintenance;

/// <summary>Recover a reviewed batch of deleted group texts and one affected thread.</summary>
internal static class IncidentHistoryCommand
{
    private static readonly FilterDefinitionBuilder<BsonDocument> F = Builders<BsonDocument>.Filter;
    private static BsonDocument Data(BsonDocument row) => BsonDocument.Parse(row["Data"].AsString);
    private static string Name(BsonDocument row) => BsonDocument.Parse(row["Metadata"].AsString)["event_name"].AsString;
    private static IEnumerable<long> Mentions(BsonDocument row) =>
        row.GetValue("MentionedUserIds", BsonNull.Value) is BsonArray ids ? ids.Select(x => x.ToInt64()) : [];

    private sealed record Step(MessageId Id, long Evidence, int Version, Guid Deletion, int? Replies, bool Pending);

    public static async Task<int> RunAsync(IServiceProvider services, IConfigurationSection config)
    {
        try
        {
            var mode = config["Mode"];
            if (mode is not ("dry-run" or "apply" or "verify") || string.IsNullOrWhiteSpace(config["Case"]))
                return 2;
            var manifest = BsonDocument.Parse(await File.ReadAllTextAsync(config["Case"]!));
            var transfer = manifest["Transfer"].ToInt64();
            var decrement = manifest["Decrement"].ToInt64();
            var deletions = manifest["Deletions"].AsBsonArray.Select(x => x.ToInt64()).ToArray();
            if (manifest["Classification"] != "confirmed" || string.IsNullOrWhiteSpace(manifest["Evidence"].AsString) ||
                deletions.Length is < 1 or > 100 || deletions.Distinct().Count() != deletions.Length ||
                deletions.Any(x => x <= transfer || x >= decrement))
                return 2;

            var db = services.GetRequiredService<IMongoDatabase>();
            var events = db.GetCollection<BsonDocument>("eventflow.events");
            var targets = deletions.Append(decrement).ToArray();
            var anchors = (await events.Find(F.In("_id", targets.Append(transfer))).ToListAsync())
                .ToDictionary(x => x["_id"].ToInt64());
            var proof = Data(anchors[transfer]);
            var request = proof["RequestInfo"];
            var uid = request["UserId"].ToInt64();
            var key = request["PermAuthKeyId"].ToInt64();
            if (Name(anchors[transfer]) != "OutboxMessageCreatedEvent" ||
                !proof["OutboxMessageItem"]["MessageAction"]["Transferred"].AsBoolean ||
                uid <= 0 || key == 0 || request["AuthKeyId"].ToInt64() == 0 || request["SessionId"].ToInt64() == 0 ||
                !await db.GetCollection<BsonDocument>("authkey-owner-registry")
                    .Find(F.Eq("PermAuthKeyId", key) & F.Eq("State", "Retired")).AnyAsync() ||
                !await db.GetCollection<BsonDocument>("eventflow-authkeyreadmodel")
                    .Find(F.Eq("AuthKeyId", key) & F.Eq("IsActive", false)).AnyAsync())
                return 1;

            var root = Data(anchors[decrement]);
            var channel = root["OwnerChannelId"].ToInt64();
            var threads = deletions.Select(i => Data(anchors[i]).GetValue("ThreadRootMessageId", BsonNull.Value))
                .Where(x => !x.IsBsonNull && x.ToInt32() != 0).ToList();
            if (Name(anchors[decrement]) != "MessageReplyCountDecrementedEvent" ||
                threads.Count != 1 || threads.Single() != root["MessageId"] ||
                !await db.GetCollection<BsonDocument>("eventflow-channelreadmodel").Find(
                    F.Eq("ChannelId", channel) & F.Eq("MegaGroup", true) & F.Eq("IsDeleted", false) &
                    F.Eq("TtlPeriod", 0) & F.Eq("LinkedChatId", BsonNull.Value)).AnyAsync())
                return 1;

            var ids = targets.Select(i => anchors[i]["AggregateId"].AsString).ToHashSet();
            if (ids.Count != targets.Length) return 1;
            var streams = (await events.Find(F.In("AggregateId", ids)).SortBy(x => x["_id"]).ToListAsync())
                .ToLookup(x => x["AggregateId"].AsString);
            var models = (await db.GetCollection<BsonDocument>("eventflow-messagereadmodel")
                .Find(F.In("_id", ids)).ToListAsync()).ToDictionary(x => x["_id"].AsString);
            var journal = db.GetCollection<BsonDocument>("incident-history-recovery")
                .WithWriteConcern(WriteConcern.WMajority.With(journal: true));
            var entry = await journal.Find(F.Eq("_id", decrement)).SingleOrDefaultAsync();
            var originals = new BsonArray { anchors[transfer] };
            var steps = new List<Step>();
            foreach (var evidence in targets)
            {
                var anchor = anchors[evidence];
                var body = Data(anchor);
                var mid = body["MessageId"].ToInt32();
                var id = MessageId.Create(channel, mid);
                var version = anchor["AggregateSequenceNumber"].ToInt32();
                var history = streams[id.Value].ToArray();
                if (id.Value != anchor["AggregateId"] || version < 2 || history.Length < version ||
                    history.Length > version + 1 || history[version - 1]["_id"].ToInt64() != evidence ||
                    history.Where((row, index) => row["AggregateSequenceNumber"].ToInt32() != index + 1).Any() ||
                    Name(history[0]) != "OutboxMessageCreatedEvent")
                    return 1;
                originals.AddRange(history.Take(version));
                var pending = history.Length == version;
                var isRoot = evidence == decrement;
                if (!pending && (entry == null ||
                    Name(history[^1]) != (isRoot ? "IncidentReplyCountRestoredEvent" : "IncidentMessageRestoredEvent") ||
                    Data(history[^1])["Evidence"].ToInt64() != evidence))
                    return 1;
                models.TryGetValue(id.Value, out var model);
                // The deleted projection is re-created at version one. The aggregate keeps its full history.
                if (model != null && (model["OwnerPeerId"].ToInt64() != channel ||
                    model["MessageId"].ToInt32() != mid || model["Version"].ToInt32() != (isRoot ? history.Length : 1)))
                    return 1;

                if (isRoot)
                {
                    var before = history[version - 2];
                    var count = body["Replies"].ToInt32() + 1;
                    if (Name(before) != "ReplyChannelMessageCompletedEvent" ||
                        Data(before)["Reply"]["Replies"].ToInt32() != count || model == null ||
                        model["ReplyCountSourceId"] != id.Value || model["ReplyCountSourceSequence"].ToInt32() != history.Length ||
                        model["Reply"]["Replies"].ToInt32() != (pending ? count - 1 : count) ||
                        (!pending && (Data(history[^1])["Replies"].ToInt32() != count || steps.Any(x => x.Pending))))
                        return 1;
                    steps.Add(new(id, evidence, version, Guid.Empty, count, pending));
                    continue;
                }

                var deletion = body["RequestInfo"];
                var item = Data(history[0])["OutboxMessageItem"].AsBsonDocument;
                var thread = body.GetValue("ThreadRootMessageId", BsonNull.Value);
                var reactionCount = version == 2 ? 0 : Data(history[version - 2])["Reactions"].AsBsonArray.Count;
                if (Name(anchor) != "ChannelMessageDeletedEvent" || body["ChannelId"].ToInt64() != channel ||
                    new[] { "UserId", "PermAuthKeyId", "AuthKeyId", "SessionId" }.Any(k => deletion[k] != request[k]) ||
                    history.Skip(1).Take(version - 2).Any(row => Name(row) != "MessageReactionsUpdatedEvent") ||
                    item["SenderUserId"].ToInt64() != uid || item["MessageId"].ToInt32() != mid ||
                    item["OwnerPeer"]["PeerId"].ToInt64() != channel ||
                    item.GetValue("TopMsgId", BsonNull.Value) != thread ||
                    pending != (model == null) || model != null && (model["SenderUserId"].ToInt64() != uid ||
                        model["Date"].ToInt64() != item["Date"].ToInt64() ||
                        model.GetValue("TopMsgId", BsonNull.Value) != thread ||
                        !Mentions(model).SequenceEqual(Mentions(item)) ||
                        (model.GetValue("RecentReactions2", BsonNull.Value) is BsonArray recent ? recent.Count : 0) != reactionCount ||
                        !model["EncryptedData"].AsByteArray.SequenceEqual(Convert.FromBase64String(item["EncryptedData"].AsString)) ||
                        Data(history[^1])["Deletion"] != deletion["RequestId"]))
                    return 1;
                steps.Add(new(id, evidence, version, Guid.Parse(deletion["RequestId"].AsString), null, pending));
            }

            var indexDeletion = manifest["IndexDeletion"].ToInt64();
            var indexAnchor = await events.Find(F.Eq("_id", indexDeletion)).SingleAsync();
            var indexId = indexAnchor["AggregateId"].AsString;
            var indexHistory = await events.Find(F.Eq("AggregateId", indexId)).SortBy(x => x["_id"]).ToListAsync();
            if (indexHistory.Count is < 2 or > 3 || Name(indexHistory[0]) != "MessageTokenCreatedEvent" ||
                Name(indexAnchor) != "MessageTokenDeletedEvent" || indexHistory[1]["_id"].ToInt64() != indexDeletion ||
                indexHistory.Where((row, i) => row["AggregateSequenceNumber"].ToInt32() != i + 1).Any())
                return 1;
            var original = Data(indexHistory[0]);
            var indexedMid = original["MessageId"].ToInt32();
            var indexedId = MessageTokenId.Create(channel, indexedMid);
            var indexedMessage = steps.Single(x => x.Id.Value == MessageId.Create(channel, indexedMid).Value);
            var indexedSource = streams[indexedMessage.Id.Value].First();
            var tokenModel = await db.GetCollection<BsonDocument>("eventflow-messagetokenreadmodel")
                .Find(F.Eq("_id", indexId)).SingleOrDefaultAsync();
            var needsIndex = indexHistory.Count == 2;
            if (indexId != indexedId.Value || indexedMessage.Evidence >= indexDeletion || indexDeletion >= decrement ||
                original["OwnerPeerId"].ToInt64() != channel || original["ToPeerId"].ToInt64() != channel ||
                original["ToPeerType"].ToInt32() != (int)PeerType.Channel || original["SenderUserId"].ToInt64() != uid ||
                original["MessageType"].ToInt32() != (int)MessageType.Text ||
                original["Date"] != Data(indexedSource)["OutboxMessageItem"]["Date"] ||
                original.ElementCount != 9 || needsIndex != (tokenModel == null) ||
                !needsIndex && (entry == null || steps.Any(x => x.Pending) ||
                    Name(indexHistory[2]) != "MessageTokenCreatedEvent" || !original.Equals(Data(indexHistory[2])) ||
                    tokenModel!["Version"].ToInt32() != indexHistory.Count || tokenModel["MessageId"].ToInt32() != indexedMid ||
                    tokenModel["OwnerPeerId"].ToInt64() != channel ||
                    !tokenModel["Tokens"].AsBsonArray.Select(x => x.ToInt64())
                        .SequenceEqual(original["Tokens"].AsBsonArray.Select(x => x.ToInt64()))))
                return 1;
            originals.AddRange(indexHistory.Take(2));
            var digest = Convert.ToHexString(SHA256.HashData(new BsonDocument
            {
                ["Manifest"] = manifest, ["Originals"] = originals
            }.ToBson()));
            var remaining = steps.Count(x => x.Pending) + (needsIndex ? 1 : 0);
            if (entry != null && (entry["Digest"] != digest || entry["Complete"].AsBoolean && remaining != 0))
                return 1;
            Console.WriteLine($"Digest={digest} Pending={remaining}");
            if (mode == "dry-run") return 0;
            if (config["Digest"] != digest) return 1;
            if (mode == "verify") return remaining == 0 && entry?["Complete"].AsBoolean == true ? 0 : 1;
            if (string.IsNullOrWhiteSpace(config["Attestation"])) return 2;
            if (remaining == 0)
            {
                if (entry!["Complete"].AsBoolean) return 0;
                var closed = await journal.UpdateOneAsync(F.Eq("_id", decrement) & F.Eq("Digest", digest),
                    Builders<BsonDocument>.Update.Set("Complete", true));
                return closed.MatchedCount == 1 ? 0 : 1;
            }
            if (entry == null)
            {
                await journal.InsertOneAsync(new BsonDocument
                {
                    ["_id"] = decrement, ["Manifest"] = manifest, ["Digest"] = digest,
                    ["Attestation"] = config["Attestation"], ["Date"] = DateTime.UtcNow, ["Complete"] = false,
                    ["Changes"] = new BsonArray(steps.Select(x => new BsonDocument
                    {
                        ["AggregateId"] = x.Id.Value, ["Version"] = x.Version, ["Evidence"] = x.Evidence,
                        ["Before"] = x.Replies.HasValue ? (x.Replies.Value - 1).ToString() : "deleted",
                        ["After"] = x.Replies?.ToString() ?? "restored"
                    }).Append(new BsonDocument
                    {
                        ["AggregateId"] = indexId, ["Version"] = 2, ["Evidence"] = indexDeletion,
                        ["Before"] = "deleted", ["After"] = "indexed"
                    }))
                });
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var publisher = (MyTelegram.EventBus.RabbitMQ.RabbitMqEventBus)services.GetRequiredService<IEventBus>();
            await publisher.ConnectPublisherOnlyAsync(timeout.Token);
            var bus = services.GetRequiredService<ICommandBus>();
            foreach (var step in steps.Where(x => x.Pending))
            {
                var result = step.Replies is int count
                    ? await bus.PublishAsync(new RestoreIncidentReplyCountCommand(step.Id, step.Version, count,
                        step.Evidence), timeout.Token)
                    : await bus.PublishAsync(new RestoreIncidentMessageCommand(step.Id, step.Version, step.Deletion,
                        uid, step.Evidence), timeout.Token);
                if (!result.IsSuccess) return 1;
            }
            if (needsIndex)
            {
                var result = await bus.PublishAsync(new RestoreIncidentIndexCommand(indexedId, channel, indexedMid,
                    uid, original["Date"].ToInt32(), original["Hashtags"].AsBsonArray.Select(x => x.AsString).ToList(),
                    original["Tokens"].AsBsonArray.Select(x => x.ToInt64()).ToList()), timeout.Token);
                if (!result.IsSuccess) return 1;
            }
            return 3; // Re-read durable events and projections before closing the journal.
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"{e.GetType().Name}: {e.StackTrace}");
            return 1;
        }
    }
}
