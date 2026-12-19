using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Photo;
using System.Security.Cryptography;

namespace MyTelegram.Messenger.CommandServer.Maintenance;

internal static partial class IncidentAccountCommand
{
    // Recreate the original projection first, switch the profile, then remove only
    // the reviewed uploads. Never delete file bodies or write to EventFlow collections.
    private static async Task<int> RestorePhotos(IServiceProvider services, IConfigurationSection config,
        IMongoDatabase db, BsonDocument request, BsonDocument user, List<BsonDocument> history)
    {
        var uid = request["User"].ToInt64();
        var start = request["Event"].ToInt64();
        var original = request["Original"].ToInt64();
        var photoDelete = request["PhotoDeletion"].ToInt64();
        var uploads = request["Uploads"].AsBsonArray.Select(v => v.ToInt64()).ToArray();
        var expected = history.Single(e => e["_id"].ToInt64() == start);
        var actor = Data(expected)["RequestInfo"];
        Check(Name(expected) == "UserProfilePhotoChangedEvent" && !Data(expected).Contains("PhotoId") &&
              uploads.Length is > 0 and <= 10 && original < start && start < photoDelete);
        var previous = history.Last(e => e["_id"].ToInt64() < start &&
            Name(e) is "UserProfilePhotoChangedEvent" or "UserProfilePhotoUploadedEvent");
        Check(previous["_id"].ToInt64() == original);
        var old = Data(previous)["PhotoId"].ToInt64();
        var journal = db.GetCollection<BsonDocument>("incident-accounts")
            .WithWriteConcern(WriteConcern.WMajority.With(journal: true));
        var entry = await journal.Find(F.Eq("_id", start)).SingleOrDefaultAsync();
        var version = entry?["Plan"]["Version"].ToInt32() ?? history.Count;
        Check(history.Count == version || history.Count == version + 1);
        var changed = history.Count > version;
        var edits = history.Take(version).Where(e => e["_id"].ToInt64() >= start &&
            Name(e) is "UserProfilePhotoChangedEvent" or "UserProfilePhotoUploadedEvent").ToList();
        foreach (var row in edits)
        {
            var item = Data(row);
            Check(item["UserId"].ToInt64() == uid && !item.GetValue("Fallback", false).AsBoolean &&
                  new[] { "UserId", "PermAuthKeyId", "AuthKeyId", "SessionId" }
                      .All(k => actor[k].ToInt64() != 0 && item["RequestInfo"][k] == actor[k]));
        }
        var added = edits.Where(e => Name(e) == "UserProfilePhotoUploadedEvent").ToList();
        Check(added.Select(e => e["_id"].ToInt64()).SequenceEqual(uploads) && edits.Last() == added.Last());
        var photos = added.Select(e => Data(e)["PhotoId"].ToInt64()).Prepend(old).ToArray();
        Check(photos.Distinct().Count() == photos.Length && user["ProfilePhotoId"].ToInt64() == (changed ? old : photos.Last()) &&
              !photos.Contains(user.GetValue("FallbackPhotoId", BsonNull.Value) is BsonInt64 f ? f.Value : 0));
        if (changed)
            Check(entry != null && Name(history.Last()) == "UserProfilePhotoChangedEvent" &&
                Data(history.Last())["RequestInfo"]["RequestId"] == entry["RequestId"] &&
                Data(history.Last())["PhotoId"].ToInt64() == old);
        var events = db.GetCollection<BsonDocument>("eventflow.events");
        var streams = (await events.Find(F.In("AggregateId", photos.Select(p => PhotoId.Create(p).Value)))
            .SortBy(e => e["_id"]).ToListAsync()).ToLookup(e => e["AggregateId"].AsString);
        var models = (await db.GetCollection<BsonDocument>("eventflow-photoreadmodel").Find(F.In("PhotoId", photos))
            .ToListAsync()).ToDictionary(e => e["PhotoId"].ToInt64());
        var pending = new List<long>();
        var evidence = new BsonArray(edits);
        foreach (var photo in photos)
        {
            var rows = streams[PhotoId.Create(photo).Value].ToArray();
            var baseline = photo == old ? 2 : 1;
            Check(rows.Length >= baseline && rows.Length <= baseline + 1 &&
                  !rows.Where((e, i) => e["AggregateSequenceNumber"].ToInt32() != i + 1).Any() &&
                  Name(rows[0]) == "PhotoCreatedEvent" && Data(rows[0])["UserId"].ToInt64() == uid &&
                  Data(rows[0])["Photo"]["Id"].ToInt64() == photo && Data(rows[0])["Photo"]["IsProfilePhoto"].AsBoolean);
            if (photo == old)
                Check(Name(rows[1]) == "PhotoDeletedEvent" && rows[1]["_id"].ToInt64() == photoDelete &&
                      Data(rows[0]).Equals(Data(rows[1])));
            else
                Check(rows[0]["_id"].ToInt64() > start);
            evidence.AddRange(rows.Take(baseline));
            if (rows.Length > baseline)
                Check(entry != null && Name(rows.Last()) == (photo == old ? "PhotoCreatedEvent" : "PhotoDeletedEvent") &&
                      Data(rows[0]).Equals(Data(rows.Last())) && (photo == old || changed));
            else
                pending.Add(photo);
            var exists = models.TryGetValue(photo, out var model);
            Check(exists == (Name(rows.Last()) == "PhotoCreatedEvent") &&
                  (!exists || model!["UserId"].ToInt64() == uid && model["IsProfilePhoto"].AsBoolean));
        }
        Check(!changed || !pending.Contains(old));
        var plan = new BsonDocument
        {
            ["Request"] = request, ["Version"] = version, ["Restore"] = old,
            ["Remove"] = new BsonArray(photos.Skip(1)),
            ["EvidenceHash"] = Convert.ToHexString(SHA256.HashData(new BsonDocument("Rows", evidence).ToBson()))
        };
        var digest = Convert.ToHexString(SHA256.HashData(plan.ToBson()));
        var done = changed && pending.Count == 0;
        Check(entry == null || entry["Digest"] == digest && (!entry["Complete"].AsBoolean || done));
        Console.WriteLine($"Digest={digest} Updated={done} Pending={pending.Count + (changed ? 0 : 1)}");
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
        {
            entry = new BsonDocument
            {
                ["_id"] = start, ["Plan"] = plan, ["Digest"] = digest, ["Complete"] = false,
                ["Attestation"] = config["Attestation"], ["RequestId"] = Guid.NewGuid().ToString(),
                ["Message"] = DateTime.UtcNow.Ticks, ["Date"] = DateTime.UtcNow.ToTimestamp()
            };
            await journal.InsertOneAsync(entry);
        }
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
        if (pending.Contains(old))
            await bus.PublishAsync(new RestoreProfilePhotoCommand(uid, old), timeout.Token);
        else if (!changed)
        {
            var info = RequestInfo.Empty with
            {
                UserId = uid, ReqMsgId = entry["Message"].ToInt64(), Date = entry["Date"].ToInt32(),
                RequestId = Guid.Parse(entry["RequestId"].AsString)
            };
            await bus.PublishAsync(new UpdateProfilePhotoCommand(UserId.Create(uid), info, old, false), timeout.Token);
        }
        else
            foreach (var photo in pending)
                await bus.PublishAsync(new DeletePhotoCommand(PhotoId.Create(photo), uid), timeout.Token);
        return 3;
    }
}
