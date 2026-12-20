using EventFlow;
using EventFlow.Extensions;
using EventFlow.MongoDB.Extensions;
using Microsoft.Extensions.DependencyInjection;
using MyTelegram.EventFlow.MongoDB.Extensions;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Conventions;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.User;
using MyTelegram.EventFlow.MongoDB;
using MyTelegram.EventFlow.MongoDB.ReadStores;
using MyTelegram.Queries;
using MyTelegram.QueryHandlers.MongoDB.User;
using MyTelegram.ReadModel.MongoDB;


const string digest = "8e64db5847499b4164a951f7e20188f327ed5f9e46163a6298d7c514f49cf242";
const string backup = "7afc7766c254cd902334f750788973d97b6d09e3261adc11483599f0487eafce";

var live = args is ["reactivate" or "verify-active" or "preflight", "tg", DeletedProfileReactivatedEvent.Operation];
var reactivate = live || args is ["reactivate" or "verify-active", "trial"];
if (!reactivate && args is not ["check" or "apply" or "verify", "trial" or "tg"])
    throw new ArgumentException("check|apply|verify trial|tg or reactivate|verify-active trial; set HISTORY_MONGO_URI");
var bytes = File.ReadAllBytes("artifacts/incident-20261218/profiles-offline/profiles.bson");
Require(Convert.ToHexStringLower(SHA256.HashData(bytes)) == digest);
if (args[0] == "apply")
{
    using var stream = File.OpenRead("/var/backups/testgram/profiles7-20261220T115303Z/mongo.archive.gz");
    Require(Convert.ToHexStringLower(SHA256.HashData(stream)) == backup);
}
ConventionRegistry.Register("history", new ConventionPack { new IgnoreExtraElementsConvention(true) }, _ => true);
var uri = new MongoUrl(Environment.GetEnvironmentVariable("HISTORY_MONGO_URI") ?? throw new ArgumentException());
if (reactivate && !live)
    Require(uri.Servers.Single().Host == "127.0.0.1" && uri.DirectConnection == true);
var db = new MongoClient(uri).GetDatabase(args[1]);
if (live)
{
    using var dump = File.OpenRead("/var/backups/testgram/reactivate7-o2GKP5Ye/backup/tg/eventflow-userreadmodel.bson");
    Require(Convert.ToHexStringLower(SHA256.HashData(dump)) ==
        "b46545effdcef3ed132fe793349d621979b8af3c10f766e57b464dc4cd979196");
}
else if (reactivate)
{
    var databases = await (await db.Client.ListDatabaseNamesAsync()).ToListAsync();
    Require(databases.All(name => name is "admin" or "config" or "local" or "trial"));
}

var profiles = new Dictionary<long, DeletedProfileHistory>();
using (var input = new MemoryStream(bytes))
{
    while (input.Position < input.Length)
    {
        var row = BsonSerializer.Deserialize<BsonDocument>(input);
        long id = row["UserId"].AsInt64;
        Require(row["_id"] == UserId.Create(id).Value && row["IsDeleted"].AsBoolean);
        var fields = row["Historical"].AsBsonDocument;
        fields.Add("UserId", id).Add("Deletion", row["Deletion"].ToInt64());
        var h = BsonSerializer.Deserialize<DeletedProfileHistory>(fields);
        var mapped = h.ToBsonDocument();
        // The Python BSON encoder emits Int32 for small document IDs in the Int64 list.
        var recent = fields["RecentEmojiStatuses"].AsBsonArray.Select(x => x.ToInt64()).ToArray();
        Require(recent.SequenceEqual(h.RecentEmojiStatuses));
        fields["RecentEmojiStatuses"] = new BsonArray(recent);
        Require(fields.ElementCount == 22 && fields.All(e => mapped[e.Name].Equals(e.Value)));
        profiles.Add(id,h);
    }
}
Require(profiles.Count == 7);
var ids = profiles.Keys;
var store = new MongoDbQueryOnlyReadModelStore<UserReadModel>(new QueryOnlyReadModelDescriptionProvider(),
    new MongoDbContext(db), NullLogger<MongoDbQueryOnlyReadModelStore<UserReadModel, IMongoDbContext>>.Instance);
var handler = new GetUserByIdQueryHandler(store);
var users = db.GetCollection<BsonDocument>("eventflow-userreadmodel");
var filter = Builders<BsonDocument>.Filter;

var events = db.GetCollection<BsonDocument>("eventflow.events");
async Task<List<Func<ICommandBus, Task>>> Check(bool complete)
{
    var pending = new List<Func<ICommandBus, Task>>();
    if (live)
    {
        // Only restore the public profile. Refuse if a prior login binding remains.
        var byUser = filter.In("UserId", ids);
        foreach (var name in new[] { "eventflow-authkeyreadmodel", "eventflow-devicereadmodel" })
            Require(!await db.GetCollection<BsonDocument>(name).Find(byUser & filter.Ne("IsActive", false)).AnyAsync());
        Require(!await db.GetCollection<BsonDocument>("passkey-readmodel").Find(byUser).AnyAsync());
        Require(!await db.GetCollection<BsonDocument>("authkey-owner-registry").Find(filter.In("OwnerUserId", ids)).AnyAsync());
        Require(!await db.GetCollection<BsonDocument>("account_deletions").Find(byUser | filter.In("_id", ids)).AnyAsync());
    }
    var matches = await users.Find(filter.In("UserId", ids) | filter.In("_id", ids.Select(i => UserId.Create(i).Value))).ToListAsync();
    Require(matches.Count == ids.Count);
    var history = await events.Find(filter.In("AggregateId", ids.Select(i => UserId.Create(i).Value)))
        .Project(new BsonDocument { { "Metadata",1 }, { "AggregateId",1 }, { "AggregateSequenceNumber",1 } }).ToListAsync();
    var audits = new Dictionary<string, BsonDocument>();
    if (reactivate)
    {
        var restored = history.Where(x => BsonDocument.Parse(x["Metadata"].AsString)["event_name"] ==
            nameof(DeletedProfileReactivatedEvent)).Select(x => x["_id"]);
        var records = await events.Find(filter.In("_id", restored)).Project(new BsonDocument
            { { "AggregateId", 1 }, { "Data", 1 } }).ToListAsync();
        audits = records.ToDictionary(x => x["AggregateId"].AsString, x => BsonDocument.Parse(x["Data"].AsString));
    }
    foreach (var (id,h) in profiles)
    {
        var identity = UserId.Create(id);
        var row = matches.Single(x => x["UserId"].ToInt64() == id);
        Require(row["_id"] == identity.Value);
        var user = (UserReadModel)(await handler.ExecuteQueryAsync(new GetUserByIdQuery(id), default))!;
        Require(user is { Bot:false, Support:false, HasPassword:false } && user.UserId == id &&
            string.IsNullOrEmpty(user.PhoneNumber) && string.IsNullOrEmpty(user.Email));
        var stream = history.Where(x => x["AggregateId"] == identity.Value).OrderBy(x=>x["AggregateSequenceNumber"]).ToArray();
        string Name(BsonDocument x) => BsonDocument.Parse(x["Metadata"].AsString)["event_name"].AsString;
        Require(stream.Single(x => Name(x)=="UserDeletedEvent")["_id"].ToInt64() == h.Deletion);
        var count = stream.Count(x=>Name(x)==nameof(DeletedProfileHistoryAttachedEvent));
        if (reactivate)
        {
            var (deletion, version) = ReactivateDeletedProfileCommand.Target(id);
            Require(deletion == h.Deletion && count == 1 && user.HistoricalProfile != null &&
                h.ToBsonDocument().Equals(user.HistoricalProfile.ToBsonDocument()) &&
                h.ToBsonDocument().Equals(row["HistoricalProfile"]));
            Require(stream.Length == user.Version && stream.Select(x => x["AggregateSequenceNumber"].ToInt32())
                .SequenceEqual(Enumerable.Range(1, stream.Length)) &&
                Name(stream[version - 1]) == nameof(DeletedProfileHistoryAttachedEvent));
            var active = user.IsDeleted == false;
            Require(user.IsDeleted.HasValue && !user.Premium && string.IsNullOrEmpty(user.UserName) &&
                stream.Length == version + (active ? 1 : 0) &&
                stream.Count(x => Name(x) == nameof(DeletedProfileReactivatedEvent)) == (active ? 1 : 0));
            if (active)
            {
                Require(Name(stream[^1]) == nameof(DeletedProfileReactivatedEvent) &&
                    user.FirstName == h.FirstName && user.LastName == h.LastName &&
                    user.NameChangeDate == h.NameChangeDate && user.About == h.About);
                var audit = audits[identity.Value];
                Require(audit["UserId"].ToInt64() == id && audit["Deletion"].ToInt64() == deletion &&
                    audit["OperationId"] == DeletedProfileReactivatedEvent.Operation &&
                    !string.IsNullOrWhiteSpace(audit["OperatorId"].AsString));
            }
            else
            {
                Require(!complete && string.IsNullOrEmpty(user.FirstName));
                pending.Add(bus => bus.PublishAsync(new ReactivateDeletedProfileCommand(id,
                    $"{Environment.UserName}@{Environment.MachineName}"), default));
            }
            Console.WriteLine($"{id} version={user.Version} active={active} history={count}");
            continue;
        }
        Require(user.IsDeleted == true);
        if (user.HistoricalProfile == null)
        {
            Require(!complete && count == 0 && !row.Contains("HistoricalProfile"));
            pending.Add(bus => bus.PublishAsync(new AttachDeletedProfileHistoryCommand(identity,stream.Length,h),default));
        }
        else Require(count == 1 && h.ToBsonDocument().Equals(user.HistoricalProfile.ToBsonDocument()) &&
            h.ToBsonDocument().Equals(row["HistoricalProfile"]));
        Console.WriteLine($"{id} version={user.Version} deleted=true history={count}");
    }
    return pending;
}
var commands = await Check(args[0] is "verify" or "verify-active");
if (args[0] is "apply" or "reactivate" && commands.Count>0)
{
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IMongoDbContext>(new MongoDbContext(db));
    services.AddReadModelMongoDbContext();
    services.AddEventFlow(options => {
        options.ConfigureMongoDb(db.Client, args[1]);
        options.UseMongoDbEventStore();
        options.AddDefaults(typeof(UserAggregate).Assembly);
        options.UseMongoDbReadModel<UserAggregate,UserId,UserReadModel>();
    });
    await using var sp = services.BuildServiceProvider();
    var bus = sp.GetRequiredService<ICommandBus>();
    foreach (var publish in commands) await publish(bus);
    await Check(true);
}
static void Require(bool valid)
{
    if (!valid) throw new InvalidDataException("History or user projection mismatch");
}
