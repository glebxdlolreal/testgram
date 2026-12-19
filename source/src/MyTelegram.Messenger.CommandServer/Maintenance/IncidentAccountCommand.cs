using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.UserName;
using MyTelegram.Messenger.Services.Fragment;
using System.Security.Cryptography;

namespace MyTelegram.Messenger.CommandServer.Maintenance;

/// <summary>Offline correction of a single reviewed user aggregate event. No session or credential writes.</summary>
internal static partial class IncidentAccountCommand
{
    private static readonly FilterDefinitionBuilder<BsonDocument> F = Builders<BsonDocument>.Filter;
    private static readonly string[] Profile = ["FirstName", "LastName", "About"];
    private static readonly string[] Names = ["UserName", "Usernames"];
    private const string TtlEvent = "UserAccountTtlUpdatedEvent";
    private static string Name(BsonDocument e) => BsonDocument.Parse(e["Metadata"].AsString)["event_name"].AsString;
    private static BsonDocument Data(BsonDocument e) => BsonDocument.Parse(e["Data"].AsString);
    private static string Field(BsonDocument doc, string field) =>
        doc.GetValue(field, BsonNull.Value) is BsonString s ? s.Value : string.Empty;
    private static IncidentProfile ReadProfile(BsonDocument doc)
    {
        Check(Profile.All(k => doc[k] is BsonString or BsonNull));
        return new(Field(doc, "FirstName"), Field(doc, "LastName"), Field(doc, "About"));
    }
    private static BsonDocument Fields(BsonDocument user, bool rename, bool ttl) =>
        ttl ? new BsonDocument("AccountTtl", user["AccountTtl"]) :
            new((rename ? Names : Profile).Select(k => new BsonElement(k, user.GetValue(k, BsonNull.Value))));
    private static void Check(bool valid)
    {
        if (!valid) throw new InvalidOperationException("Unverified account history or conflicting state");
    }

    private static BsonDocument Previous(List<BsonDocument> history, BsonDocument current, bool rename,
        BsonDocument? lastProfile = null)
    {
        var target = history[^1];
        var data = Data(target);
        if (Name(target) == TtlEvent)
        {
            var previous = Data(history.SkipLast(1).Last(e => Name(e) is "UserCreatedEvent" or TtlEvent));
            var days = previous["AccountTtl"].AsInt32;
            Check(data["UserId"] == current["UserId"] && previous["UserId"] == current["UserId"] &&
                  data["AccountTtl"] == current["AccountTtl"] && days is >= 30 and <= 730 &&
                  days > data["AccountTtl"].AsInt32);
            return new BsonDocument("AccountTtl", days);
        }
        var before = Fields(current, rename, false);
        if (rename)
        {
            Check(Name(target) == "UserNameUpdatedEvent" &&
                  data["UserItem"]["UserId"].ToInt64() == current["UserId"].ToInt64() &&
                  Field(data["UserItem"].AsBsonDocument, "UserName") == Field(current, "UserName"));
            var old = Field(data, "OldUserName");
            Check(!string.Equals(old, Field(current, "UserName"), StringComparison.OrdinalIgnoreCase));
            before["UserName"] = old;
            // ChangeEditable preserves the position and activity of an existing editable name.
            // Adding/removing an entry in a nonempty vector requires a separate vector replay.
            if (before["Usernames"] is BsonArray { Count: > 0 } list)
            {
                var prior = list.DeepClone().AsBsonArray;
                var editable = prior.Single(x => x["Editable"].AsBoolean).AsBsonDocument;
                Check(old.Length > 0 && editable["Username"] == current["UserName"] &&
                      !prior.Any(x => string.Equals(x["Username"].AsString, old, StringComparison.OrdinalIgnoreCase)));
                editable["Username"] = old;
                before["Usernames"] = prior;
            }
            return before;
        }
        Check(Name(target) == "UserProfileUpdatedEvent" && data["UserId"].ToInt64() == current["UserId"].ToInt64());
        var first = "";
        var last = "";
        var about = "";
        foreach (var row in history.SkipLast(1))
        {
            var item = Data(row);
            switch (Name(row))
            {
                case "UserCreatedEvent":
                case "UserProfileUpdatedEvent":
                    first = Field(item, "FirstName");
                    last = Field(item, "LastName");
                    if (item.Contains("About") && !item["About"].IsBsonNull) about = Field(item, "About");
                    break;
                case "UserFirstNameUpdatedEvent": first = Field(item, "FirstName"); break;
                case "UserAboutUpdatedEvent": about = Field(item, "About"); break;
                case "UserDeletedEvent": throw new InvalidOperationException();
            }
        }
        data = lastProfile ?? data;
        Check(first.Length > 0 && Field(current, "FirstName") == Field(data, "FirstName") &&
              Field(current, "LastName") == Field(data, "LastName") &&
              Field(current, "About") == (data.Contains("About") && !data["About"].IsBsonNull ? Field(data, "About") : about));
        before["FirstName"] = first;
        before["LastName"] = last.Length == 0 ? BsonNull.Value : last;
        before["About"] = about.Length == 0 ? BsonNull.Value : about;
        return before;
    }

    // Only accept an explicitly reviewed sequence. A later save from another session
    // must carry exactly the same values and must not have changed either field.
    private static BsonDocument ReviewSeries(List<BsonDocument> history, int index, int version,
        BsonArray reviewed, long userId)
    {
        var rows = history.Skip(index - 1).Take(version - index + 1)
            .Where(e => Name(e) == "UserProfileUpdatedEvent").ToArray();
        Check(rows.Length >= 2 && reviewed.Select(i => i.ToInt64()).SequenceEqual(rows.Select(r => r["_id"].ToInt64())));
        var first = Data(rows[0])["RequestInfo"];
        BsonDocument? previous = null;
        foreach (var row in rows)
        {
            var next = Data(row);
            var info = next["RequestInfo"];
            Check(next["UserId"].ToInt64() == userId && info["UserId"].ToInt64() == userId &&
                  next.Contains("About") && !next["About"].IsBsonNull);
            if (new[] { "PermAuthKeyId", "AuthKeyId", "SessionId" }.Any(k => first[k].ToInt64() == 0 || info[k] != first[k]))
                Check(previous != null && Profile.All(k => Field(next, k) == Field(previous, k)) &&
                      !next.GetValue("NameChanged", false).AsBoolean && !next.GetValue("AboutChanged", false).AsBoolean);
            previous = next;
        }
        return previous!;
    }

    public static async Task<int> RunAsync(IServiceProvider services, IConfigurationSection config)
    {
        try
        {
            var mode = config["Mode"];
            Check(mode is "apply" or "dry-run" or "verify");
            var request = BsonDocument.Parse(await File.ReadAllTextAsync(config["Case"]!));
            var id = request["Event"].ToInt64();
            Check(id > 0 && !string.IsNullOrWhiteSpace(Field(request, "Evidence")));
            var db = services.GetRequiredService<IMongoDatabase>();
            // This tool reads both the stream and its projection from the journal database.
            // A partial override during a rehearsal must not publish into another database.
            var settings = services.GetRequiredService<IConfiguration>();
            if (settings["App:DatabaseName"] != db.DatabaseNamespace.DatabaseName ||
                settings["App:ReadModelDatabaseName"] != db.DatabaseNamespace.DatabaseName)
            {
                Console.Error.WriteLine("IncidentAccount requires events and read models in the same database");
                return 1;
            }
            var events = db.GetCollection<BsonDocument>("eventflow.events");
            var target = await events.Find(F.Eq("_id", id)).SingleAsync();
            var rename = Name(target) == "UserNameUpdatedEvent";
            var ttl = Name(target) == TtlEvent;
            var uid = request["User"].ToInt64();
            var aggregate = UserId.Create(uid);
            Check(uid > 0 && target["AggregateId"] == aggregate.Value &&
                  Data(target)["RequestInfo"]["UserId"].ToInt64() == uid);
            var user = await db.GetCollection<BsonDocument>("eventflow-userreadmodel")
                .Find(F.Eq("_id", aggregate.Value) & F.Eq("UserId", uid)).SingleAsync();
            Check(!PeerKindHelper.IsSystemUserId(uid) &&
                  (!long.TryParse(services.GetRequiredService<IOptionsMonitor<MyTelegram.Messenger.MyTelegramMessengerServerOptions>>().CurrentValue.SupportUserId,
                      out var supportId) || uid != supportId) &&
                  !user["Bot"].AsBoolean && !user["Support"].AsBoolean);
            var journal = db.GetCollection<BsonDocument>("incident-accounts")
                .WithWriteConcern(WriteConcern.WMajority.With(journal: true));
            var entry = await journal.Find(F.Eq("_id", id)).SingleOrDefaultAsync();
            var history = await events.Find(F.Eq("AggregateId", aggregate.Value))
                .Sort(Builders<BsonDocument>.Sort.Ascending("AggregateSequenceNumber")).ToListAsync();
            Check(history.Count > 0 && Name(history[0]) == "UserCreatedEvent" &&
                  history.Select((e, i) => e["AggregateSequenceNumber"].ToInt32() == i + 1).All(x => x));
            if (request.Contains("AccountDeletion"))
                return await RepairDeletedGallery(services, config, db, request, user, history);
            // Older active projections store null. Reject a deletion even if its projection is behind.
            Check((user["IsDeleted"].IsBsonNull || user["IsDeleted"] == false) &&
                  !history.Any(e => Name(e) == "UserDeletedEvent"));
            if (request.Contains("PhotoDeletion"))
                return await RestorePhotos(services, config, db, request, user, history);
            var index = target["AggregateSequenceNumber"].ToInt32();
            BsonDocument? lastProfile = null;
            if (request.TryGetValue("ProfileSeries", out var series))
            {
                Check(Name(target) == "UserProfileUpdatedEvent");
                lastProfile = ReviewSeries(history, index, entry?["Plan"]["Version"].ToInt32() ?? history.Count,
                    series.AsBsonArray, uid);
            }
            var current = Fields(user, rename, ttl);
            var plan = entry?["Plan"].AsBsonDocument ?? new BsonDocument
            {
                ["Request"] = request, ["Before"] = current, ["After"] = Previous(history.Take(index).ToList(), user, rename, lastProfile),
                ["Version"] = history.Count
            };
            var digest = Convert.ToHexString(SHA256.HashData(plan.ToBson()));
            Check(plan["Request"] == request && (entry == null || entry["Digest"] == digest));
            var before = plan["Before"].AsBsonDocument;
            var after = plan["After"].AsBsonDocument;
            var version = plan["Version"].ToInt32();
            Check(index <= version && history.Count >= version);
            // A profile and a primary username may be restored independently. Accept a
            // subsequent correction only if it belongs to a completed sibling journal.
            foreach (var other in history.Skip(index).Where(e => e["AggregateSequenceNumber"].ToInt32() != version + 1))
            {
                if (lastProfile != null && (Name(other) is TtlEvent or "UserProfilePhotoUploadedEvent" or "UserProfilePhotoChangedEvent" ||
                    Name(other) == "UserProfileUpdatedEvent" && other["AggregateSequenceNumber"].ToInt32() <= version))
                    continue;
                // TTL is independent of profile edits, but never replay across
                // a later TTL decision, deletion or restoration.
                if (ttl)
                {
                    Check(Name(other) is "CheckUserStatusCompletedEvent" or "UserProfileUpdatedEvent" or
                        "UserProfilePhotoChangedEvent" or "UserProfilePhotoUploadedEvent" or "UserNameUpdatedEvent");
                    continue;
                }
                if (Name(other) == "CheckUserStatusCompletedEvent" ||
                    (!rename && Name(other) is "UserNameUpdatedEvent" or "UserHasPasswordUpdatedEvent"))
                    continue;
                Check(rename && Name(other) == "UserProfileUpdatedEvent" &&
                      await journal.Find(F.Eq("RequestId", Data(other)["RequestInfo"]["RequestId"]) &
                          F.Eq("Plan.Request.User", uid) & F.Eq("Complete", true)).AnyAsync());
            }
            var changed = history.Count > version;
            if (changed)
                Check(entry != null && Name(history[version]) == Name(target) &&
                      Guid.Parse(Data(history[version])["RequestInfo"]["RequestId"].AsString) ==
                      Guid.Parse(entry!["RequestId"].AsString));
            Check(before != after && current == (changed ? after : before));

            var remove = rename ? Field(before, "UserName") : "";
            var restore = rename ? Field(after, "UserName") : "";
            var peer = uid.ToUserPeer();
            async Task<bool> Owned(string name)
            {
                if (name.Length == 0) return false;
                Check(await services.GetRequiredService<IFragmentCollectibleCatalog>().FindUsernameAsync(name) == null);
                var record = await db.GetCollection<BsonDocument>("eventflow-usernamereadmodel")
                    .Find(F.Eq("_id", UserNameId.Create(name).Value)).SingleOrDefaultAsync();
                if (record == null) return false;
                Check(record["PeerId"].ToInt64() == uid && record["PeerType"].ToInt32() == (int)peer.PeerType &&
                      string.Equals(record["UserName"].AsString, name, StringComparison.OrdinalIgnoreCase));
                return true;
            }
            var reserved = await Owned(restore);
            var existing = await Owned(remove);
            Check((!changed || restore.Length == 0 || reserved) && (changed || remove.Length == 0 || existing));
            Check(entry != null || !reserved);
            var complete = changed && !existing;
            Console.WriteLine($"Digest={digest} Updated={changed} Reserved={reserved} Released={!existing}");
            if (mode == "dry-run")
            {
                Console.WriteLine(plan.ToJson());
                return 0;
            }
            Check(config["Digest"] == digest);
            if (entry?["Complete"].AsBoolean == true) return complete ? 0 : 1;
            Check(mode == "apply" && Field(request, "Classification") == "confirmed" &&
                  !string.IsNullOrWhiteSpace(config["Attestation"]));
            if (entry == null)
            {
                entry = new BsonDocument
                {
                    ["_id"] = id, ["Plan"] = plan, ["Digest"] = digest, ["Complete"] = false,
                    ["Attestation"] = config["Attestation"], ["RequestId"] = Guid.NewGuid().ToString(),
                    ["Message"] = DateTime.UtcNow.Ticks, ["Date"] = DateTime.UtcNow.ToTimestamp()
                };
                await journal.InsertOneAsync(entry);
            }
            if (complete)
            {
                var result = await journal.UpdateOneAsync(F.Eq("_id", id) & F.Eq("Digest", digest),
                    Builders<BsonDocument>.Update.Set("Complete", true));
                return result.MatchedCount == 1 ? 0 : 1;
            }
            var requestInfo = RequestInfo.Empty with
            {
                UserId = uid, ReqMsgId = entry["Message"].ToInt64(), Date = entry["Date"].ToInt32(),
                RequestId = Guid.Parse(entry["RequestId"].AsString)
            };
            var bus = services.GetRequiredService<ICommandBus>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var publisher = (MyTelegram.EventBus.RabbitMQ.RabbitMqEventBus)services.GetRequiredService<IEventBus>();
            await publisher.ConnectPublisherOnlyAsync(timeout.Token);
            if (restore.Length > 0 && !reserved)
                await bus.PublishAsync(new CreateUserNameCommand(UserNameId.Create(restore), peer, restore, checked((int)requestInfo.Date)));
            else if (ttl)
                await bus.PublishAsync(new UpdateAccountTtlCommand(aggregate, requestInfo, after["AccountTtl"].AsInt32));
            else if (!rename)
                await bus.PublishAsync(new RestoreAccountProfileCommand(aggregate, requestInfo, version,
                    ReadProfile(before), ReadProfile(after)), timeout.Token);
            else if (!changed)
                await bus.PublishAsync(new UpdateUserNameCommand2(aggregate, requestInfo, restore));
            else
                await bus.PublishAsync(new DeleteUserNameCommand(UserNameId.Create(remove), peer));
            return 3; // Check the resulting event and projection before proceeding to the next step.
        }
        catch (Exception error)
        {
            var cause = error.GetBaseException();
            var method = cause.TargetSite;
            Console.Error.WriteLine($"{cause.GetType().Name} at {method?.DeclaringType?.Name}.{method?.Name}");
            return 1;
        }
    }
}
