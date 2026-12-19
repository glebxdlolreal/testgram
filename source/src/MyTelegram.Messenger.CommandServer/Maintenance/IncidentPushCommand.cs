using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.PushDevice;
using System.Security.Cryptography;

namespace MyTelegram.Messenger.CommandServer.Maintenance;

/// <summary>Withdraw one unchanged push binding from a confirmed, retired session.</summary>
internal static class IncidentPushCommand
{
    private static readonly FilterDefinitionBuilder<BsonDocument> F = Builders<BsonDocument>.Filter;
    private static BsonDocument Data(BsonDocument row) => BsonDocument.Parse(row["Data"].AsString);
    private static string Name(BsonDocument row) => BsonDocument.Parse(row["Metadata"].AsString)["event_name"].AsString;

    public static async Task<int> RunAsync(IServiceProvider services, IConfigurationSection config)
    {
        try
        {
            var mode = config["Mode"];
            if (mode is not ("dry-run" or "apply" or "verify") ||
                !long.TryParse(config["Registration"], out var registration) || registration <= 0 ||
                !long.TryParse(config["Transfer"], out var transfer) || transfer <= registration)
                return 2;
            var db = services.GetRequiredService<IMongoDatabase>();
            var events = db.GetCollection<BsonDocument>("eventflow.events");
            var origin = await events.Find(F.Eq("_id", registration)).SingleAsync();
            var evidence = await events.Find(F.Eq("_id", transfer)).SingleAsync();
            if (Name(origin) != "PushDeviceRegisteredEvent" || Name(evidence) != "OutboxMessageCreatedEvent" ||
                !Data(evidence)["OutboxMessageItem"]["MessageAction"]["Transferred"].AsBoolean)
                return 1;
            var data = Data(origin);
            var request = data["RequestInfo"];
            var linked = Data(evidence)["RequestInfo"];
            var uid = data["UserId"].ToInt64();
            var key = data["PermAuthKeyId"].ToInt64();
            if (uid <= 0 || key == 0 || uid != request["UserId"].ToInt64() || key != request["PermAuthKeyId"].ToInt64() ||
                request["SessionId"].ToInt64() == 0 || request["AuthKeyId"].ToInt64() == 0 ||
                string.IsNullOrWhiteSpace(request["ConnectionId"].AsString) ||
                new[] { "UserId", "PermAuthKeyId", "AuthKeyId", "SessionId", "ConnectionId" }
                    .Any(field => request[field] != linked[field]))
                return 1;

            var retired = await db.GetCollection<BsonDocument>("authkey-owner-registry")
                .Find(F.Eq("PermAuthKeyId", key) & F.Eq("State", "Retired")).AnyAsync();
            var inactive = await db.GetCollection<BsonDocument>("eventflow-authkeyreadmodel")
                .Find(F.Eq("AuthKeyId", key) & F.Eq("IsActive", false)).AnyAsync();
            if (!retired || !inactive) return 1;

            var token = data["Token"].AsString;
            var type = data["TokenType"].AsInt32;
            var id = PushDeviceId.Create(token, uid);
            if (origin["AggregateId"].AsString != id.Value) return 1;
            var seq = origin["AggregateSequenceNumber"].ToInt64();
            var last = await events.Find(F.Eq("AggregateId", id.Value))
                .SortByDescending(x => x["AggregateSequenceNumber"]).FirstAsync();
            var device = await db.GetCollection<BsonDocument>("eventflow-pushdevicereadmodel")
                .Find(F.Eq("_id", id.Value)).SingleOrDefaultAsync();
            var journal = db.GetCollection<BsonDocument>("incident-push-revocations")
                .WithWriteConcern(WriteConcern.WMajority.With(journal: true));
            var entry = await journal.Find(F.Eq("_id", registration)).SingleOrDefaultAsync();

            var digest = Convert.ToHexString(SHA256.HashData(new BsonDocument
            {
                ["Origin"] = origin, ["Transfer"] = evidence
            }.ToBson()));
            if (entry != null && entry["Digest"].AsString != digest) return 1;
            var pending = last["_id"].ToInt64() == registration;
            if (pending)
            {
                if (device == null || device["Version"].ToInt64() != seq ||
                    device["UserId"].ToInt64() != uid || device["PermAuthKeyId"].ToInt64() != key ||
                    device["Token"].AsString != token || device["TokenType"].ToInt32() != type ||
                    entry?["Complete"].AsBoolean == true)
                    return 1;
            }
            else if (entry == null || last["AggregateSequenceNumber"].ToInt64() != seq + 1 ||
                     Name(last) != "PushDeviceUnRegisteredEvent" ||
                     Data(last)["RequestInfo"]["RequestId"] != entry["RequestId"] || device != null)
                return 1;

            Console.WriteLine($"Digest={digest} Pending={(pending ? 1 : 0)}");
            if (mode == "dry-run") return 0;
            if (config["Digest"] != digest) return 1;
            if (mode == "verify") return !pending && entry?["Complete"].AsBoolean == true ? 0 : 1;
            if (string.IsNullOrWhiteSpace(config["Attestation"])) return 2;
            if (!pending)
            {
                if (entry!["Complete"].AsBoolean) return 0;
                var closed = await journal.UpdateOneAsync(F.Eq("_id", registration) & F.Eq("Digest", digest),
                    Builders<BsonDocument>.Update.Set("Complete", true).Set("Event", last["_id"]));
                return closed.MatchedCount == 1 ? 0 : 1;
            }
            if (entry == null)
            {
                entry = new BsonDocument
                {
                    ["_id"] = registration, ["Transfer"] = transfer, ["Digest"] = digest,
                    ["RequestId"] = Guid.NewGuid().ToString(), ["Attestation"] = config["Attestation"],
                    ["Date"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["Complete"] = false
                };
                await journal.InsertOneAsync(entry);
            }
            var info = RequestInfo.Empty with
            {
                UserId = uid, PermAuthKeyId = key, RequestId = Guid.Parse(entry["RequestId"].AsString),
                Date = entry["Date"].ToInt64(), ReqMsgId = entry["Date"].ToInt64() * 10000
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var publisher = (MyTelegram.EventBus.RabbitMQ.RabbitMqEventBus)services.GetRequiredService<IEventBus>();
            await publisher.ConnectPublisherOnlyAsync(timeout.Token);
            await services.GetRequiredService<ICommandBus>().PublishAsync(
                new UnRegisterDeviceCommand(id, info, type, token, []), timeout.Token);
            return 3;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"{e.GetType().Name}: {e.StackTrace}");
            return 1;
        }
    }
}
