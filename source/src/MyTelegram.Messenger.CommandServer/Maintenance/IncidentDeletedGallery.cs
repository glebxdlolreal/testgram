using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Photo;

namespace MyTelegram.Messenger.CommandServer.Maintenance;

internal static partial class IncidentAccountCommand
{
    // A deleted account's gallery is a separate set of aggregates. Never change
    // the user, phone, password or sessions while repairing these projections.
    private static async Task<int> RepairDeletedGallery(IServiceProvider services, IConfigurationSection config,
        IMongoDatabase db, BsonDocument request, BsonDocument user, List<BsonDocument> history)
    {
        var uid = user["UserId"].ToInt64();
        var start = request["Event"].ToInt64();
        var marker = request["Defacement"].ToInt64();
        var deletion = request["AccountDeletion"].ToInt64();
        Check(user["IsDeleted"] == true && Field(user, "PhoneNumber").Length == 0 && user["HasPassword"] == false &&
              user["ProfilePhotoId"].IsBsonNull && user["FallbackPhotoId"].IsBsonNull &&
              marker < start && start < deletion && history[^2]["_id"].ToInt64() == deletion &&
              Name(history[^2]) == "UserDeletedEvent" && Name(history[^1]) == "UserHasPasswordUpdatedEvent" &&
              !Data(history[^1]).GetValue("HasPassword", false).AsBoolean);
        var upload = history.Single(e => e["_id"].ToInt64() == start);
        var mark = history.Single(e => e["_id"].ToInt64() == marker);
        Check(Name(mark) == "UserProfileUpdatedEvent" && Name(upload) == "UserProfilePhotoUploadedEvent" &&
              !Data(upload).GetValue("Fallback", false).AsBoolean && !history.Any(e =>
                  e["_id"].ToInt64() > start && Name(e) is "UserProfilePhotoChangedEvent" or "UserProfilePhotoUploadedEvent"));
        var actor = Data(upload)["RequestInfo"];
        Check(actor["UserId"].ToInt64() == uid && actor["SessionId"].ToInt64() != 0 &&
              actor["SessionId"] == Data(mark)["RequestInfo"]["SessionId"] &&
              new[] { mark, upload, history[^2] }.All(e => Data(e)["UserId"].ToInt64() == uid &&
                  new[] { "UserId", "PermAuthKeyId", "AuthKeyId" }.All(k =>
                      actor[k].ToInt64() != 0 && Data(e)["RequestInfo"][k] == actor[k])));
        Check(await db.GetCollection<BsonDocument>("authkey-owner-registry").CountDocumentsAsync(
            F.Eq("PermAuthKeyId", actor["PermAuthKeyId"]) & F.Eq("State", "Retired")) == 1);
        var remove = Data(upload)["PhotoId"].ToInt64();
        long? restore = null;
        if (request.TryGetValue("Original", out var source))
        {
            var previous = history.Last(e => e["_id"].ToInt64() < marker &&
                Name(e) is "UserProfilePhotoChangedEvent" or "UserProfilePhotoUploadedEvent");
            Check(previous["_id"].ToInt64() == source.ToInt64() &&
                  Data(previous)["UserId"].ToInt64() == uid && !Data(previous).GetValue("Fallback", false).AsBoolean &&
                  Data(previous)["RequestInfo"]["PermAuthKeyId"] != actor["PermAuthKeyId"]);
            restore = Data(previous)["PhotoId"].ToInt64();
            Check(restore > 0 && restore != remove);
        }

        var ids = restore.HasValue ? new[] { restore.Value, remove } : [remove];
        var streams = (await db.GetCollection<BsonDocument>("eventflow.events")
                .Find(F.In("AggregateId", ids.Select(id => PhotoId.Create(id).Value)))
                .SortBy(e => e["AggregateSequenceNumber"]).ToListAsync()).ToLookup(e => e["AggregateId"].AsString);
        var gallery = await db.GetCollection<BsonDocument>("eventflow-photoreadmodel")
            .Find(F.In("PhotoId", ids) | (F.Eq("UserId", uid) & F.Eq("IsProfilePhoto", true))).ToListAsync();
        Check(gallery.All(m => ids.Contains(m["PhotoId"].ToInt64()) && m["UserId"].ToInt64() == uid &&
                               m["IsProfilePhoto"] == true));
        var journal = db.GetCollection<BsonDocument>("incident-accounts")
            .WithWriteConcern(WriteConcern.WMajority.With(journal: true));
        var entry = await journal.Find(F.Eq("_id", start)).SingleOrDefaultAsync();
        var evidence = new BsonArray(history);
        var pending = new List<long>();
        foreach (var id in ids)
        {
            var stream = streams[PhotoId.Create(id).Value].ToArray();
            var originalSize = id == restore ? 2 : 1;
            Check(stream.Length >= originalSize && stream.Length <= originalSize + 1 &&
                  stream.Select((e, i) => e["AggregateSequenceNumber"].ToInt32() == i + 1).All(x => x) &&
                  Name(stream[0]) == "PhotoCreatedEvent" && Data(stream[0])["UserId"].ToInt64() == uid &&
                  Data(stream[0])["Photo"]["Id"].ToInt64() == id && Data(stream[0])["Photo"]["IsProfilePhoto"] == true &&
                  stream.All(e => Data(e).Equals(Data(stream[0]))));
            if (id == restore)
            {
                var deleted = stream[1]["_id"].ToInt64();
                Check(Name(stream[1]) == "PhotoDeletedEvent" && deleted == request["PhotoDeletion"].ToInt64() &&
                      stream[0]["_id"].ToInt64() < request["Original"].ToInt64() && start < deleted && deleted < deletion);
            }
            else
                Check(marker < stream[0]["_id"].ToInt64() && stream[0]["_id"].ToInt64() < start);
            evidence.AddRange(stream.Take(originalSize));
            if (stream.Length == originalSize)
                pending.Add(id);
            else
                Check(entry != null && pending.Count == 0 && stream[^1]["_id"].ToInt64() > deletion &&
                      Name(stream[^1]) == (id == restore ? "PhotoCreatedEvent" : "PhotoDeletedEvent"));
            var model = gallery.SingleOrDefault(m => m["PhotoId"].ToInt64() == id);
            Check((model != null) == (Name(stream[^1]) == "PhotoCreatedEvent"));
        }

        var plan = new BsonDocument
        {
            ["Request"] = request, ["Remove"] = remove, ["Restore"] = restore ?? 0,
            ["History"] = Convert.ToHexString(SHA256.HashData(new BsonDocument("Events", evidence).ToBson()))
        };
        var digest = Convert.ToHexString(SHA256.HashData(plan.ToBson()));
        var done = pending.Count == 0;
        Check(entry == null || entry["Digest"] == digest && (!entry["Complete"].AsBoolean || done));
        Console.WriteLine($"Digest={digest} Updated={done} Pending={pending.Count}");
        if (config["Mode"] == "dry-run")
        {
            Console.WriteLine(plan.ToJson());
            return 0;
        }
        Check(config["Digest"] == digest);
        if (entry?["Complete"].AsBoolean == true) return done ? 0 : 1;
        Check(config["Mode"] == "apply" && request["Classification"] == "confirmed" &&
              !string.IsNullOrWhiteSpace(config["Attestation"]));
        if (entry == null)
            await journal.InsertOneAsync(new BsonDocument
            {
                ["_id"] = start, ["Plan"] = plan, ["Digest"] = digest,
                ["Complete"] = false, ["Attestation"] = config["Attestation"]
            });
        if (done)
        {
            var result = await journal.UpdateOneAsync(F.Eq("_id", start) & F.Eq("Digest", digest),
                Builders<BsonDocument>.Update.Set("Complete", true));
            return result.MatchedCount == 1 ? 0 : 1;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var publisher = (MyTelegram.EventBus.RabbitMQ.RabbitMqEventBus)services.GetRequiredService<IEventBus>();
        await publisher.ConnectPublisherOnlyAsync(timeout.Token);
        var bus = services.GetRequiredService<ICommandBus>();
        if (pending[0] == restore)
            await bus.PublishAsync(new RestoreProfilePhotoCommand(uid, pending[0]), timeout.Token);
        else
            await bus.PublishAsync(new DeletePhotoCommand(PhotoId.Create(remove), uid), timeout.Token);
        return 3;
    }
}
