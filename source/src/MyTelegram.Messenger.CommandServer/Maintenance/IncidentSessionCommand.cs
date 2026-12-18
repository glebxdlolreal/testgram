using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Device;
using System.Security.Cryptography;

namespace MyTelegram.Messenger.CommandServer.Maintenance;

/// <summary>Evict a single restricted permanent key through the normal revocation path.</summary>
internal static class IncidentSessionCommand
{
    public static async Task<int> RunAsync(IServiceProvider services, IConfigurationSection config)
    {
        try
        {
            var db = services.GetRequiredService<IMongoDatabase>();
            var mode = config["Mode"];
            if (mode is not ("dry-run" or "apply" or "verify") ||
                config["Case"] is not { Length: > 0 } path)
                return 2;
            var request = BsonDocument.Parse(await File.ReadAllTextAsync(path));
            var key = request["Key"].AsInt64;
            var user = request["User"].ToInt64();
            if (key == 0 || user <= 0 || string.IsNullOrWhiteSpace(request["Evidence"].AsString))
                return 2;

            var f = Builders<BsonDocument>.Filter;
            var byKey = f.Eq("PermAuthKeyId", key);
            var registry = await db.GetCollection<BsonDocument>("authkey-owner-registry")
                .Find(byKey).SingleAsync();
            var state = registry["State"].AsString;
            if (state is not ("Quarantined" or "Retired") ||
                (state == "Quarantined" && !registry["HistoricalOwners"].AsBsonArray.Any(v => v.ToInt64() == user)))
                return 1;
            var fields = Builders<BsonDocument>.Projection.Include("UserId").Include("IsActive").Include("Version");
            var auth = await db.GetCollection<BsonDocument>("eventflow-authkeyreadmodel")
                .Find(f.Eq("AuthKeyId", key)).Project(fields).SingleAsync();
            var device = await db.GetCollection<BsonDocument>("eventflow-devicereadmodel")
                .Find(byKey).Project(fields.Include("TempAuthKeyId")).SingleAsync();
            if (auth["UserId"].ToInt64() != user || device["UserId"].ToInt64() != user)
                return 1;
            var journal = db.GetCollection<BsonDocument>("incident-session-revocations")
                .WithWriteConcern(WriteConcern.WMajority.With(journal: true));
            BsonValue journalId = new BsonInt64(key);
            if (request.TryGetValue("RecreatedVersion", out var replay))
            {
                var parent = await journal.Find(f.Eq("_id", key)).SingleAsync();
                if (!parent["Complete"].AsBoolean || auth["IsActive"].AsBoolean ||
                    parent["Before"]["Request"]["User"].ToInt64() != user ||
                    replay.ToInt64() <= parent["Before"]["Device"]["Version"].ToInt64() ||
                    (device["IsActive"].AsBoolean && device["Version"].ToInt64() != replay.ToInt64()))
                    return 1;
                journalId = new BsonDocument { ["Key"] = key, ["RecreatedVersion"] = replay.ToInt64() };
            }
            var entry = await journal.Find(f.Eq("_id", journalId)).SingleOrDefaultAsync();
            var before = new BsonDocument
            {
                ["Request"] = request, ["Registry"] = registry, ["Auth"] = auth, ["Device"] = device
            };
            var plan = entry?["Before"].AsBsonDocument ?? before;
            var digest = Convert.ToHexString(SHA256.HashData(plan.ToBson()));
            var active = auth["IsActive"].AsBoolean;
            var registered = device["IsActive"].AsBoolean;
            if (plan["Request"] != request || plan["Registry"] != registry ||
                (active && plan["Auth"] != auth) || (registered && plan["Device"] != device))
                return 1;
            Console.WriteLine($"Digest={digest} State={state} Active={active} Registered={registered}");
            if (mode == "dry-run") return 0;
            if (digest != config["Digest"]) return 1;
            if (!active && !registered)
            {
                if (entry == null) return 1;
                if (!entry["Complete"].AsBoolean && mode == "apply")
                    await journal.UpdateOneAsync(f.Eq("_id", journalId) & f.Eq("Digest", digest),
                        Builders<BsonDocument>.Update.Set("Complete", true));
                return mode == "apply" || entry["Complete"].AsBoolean ? 0 : 1;
            }
            if (mode != "apply" || string.IsNullOrWhiteSpace(config["Attestation"]) ||
                entry?["Complete"].AsBoolean == true)
                return 1;
            if (entry == null)
                await journal.InsertOneAsync(new BsonDocument
                {
                    ["_id"] = journalId, ["Before"] = plan, ["Digest"] = digest,
                    ["Attestation"] = config["Attestation"], ["Complete"] = false
                });
            var bus = services.GetRequiredService<IEventBus>();
            if (bus is not MyTelegram.EventBus.RabbitMQ.RabbitMqEventBus publisher) return 1;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await publisher.ConnectPublisherOnlyAsync(timeout.Token);
            if (registered)
                await services.GetRequiredService<ICommandBus>().PublishAsync(
                    new UnRegisterDeviceForAuthKeyCommand(DeviceId.Create(key), key, device["TempAuthKeyId"].ToInt64()));
            // Match AccountDeletionService.RevokeSessionAsync and the expiry sweeper:
            // invalidate just this key in the session server after device removal.
            if (active)
                await bus.PublishAsync(new SessionRevokedEvent(0, user, [key]));
            // Publishing does not prove the session server accepted the revocation.
            // Run again after projection catch-up to finalize and verify.
            Console.WriteLine("Pending projection verification");
            return 3;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetType().Name);
            return 1;
        }
    }
}
