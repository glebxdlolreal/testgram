using MyTelegram.Messenger.Services.Auth;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;


namespace MyTelegram.Messenger.CommandServer.Maintenance;

/// <summary>
/// Rebuilds the durable permanent-auth-key owner registry from immutable Device history.
/// Run with all command/query writers stopped. This command never writes eventflow collections.
/// </summary>
internal static class AuthKeyOwnerRegistryMigrationCommand
{
    public const string SectionName = "AuthKeyOwnerRegistryMigration";
    private const string RegistryCollection = "authkey-owner-registry";
    private const string JournalCollection = "authkey-owner-registry-migration-journal";

    public static async Task<int> RunAsync(IConfigurationSection section,
        CancellationToken cancellationToken = default)
    {
        var mode = section["Mode"];
        if (mode is not ("Discover" or "Apply" or "Verify"))
        {
            Console.Error.WriteLine($"{SectionName}:Mode must be Discover, Apply or Verify, got '{mode}'.");
            return 2;
        }

        var connection = Environment.GetEnvironmentVariable("AUTH_OWNER_MONGO_URI");
        var name = section["Database"];
        if (string.IsNullOrWhiteSpace(connection) || string.IsNullOrWhiteSpace(name))
        {
            Console.Error.WriteLine("Specify AUTH_OWNER_MONGO_URI and AuthKeyOwnerRegistryMigration:Database.");
            return 2;
        }

        using var client = new MongoClient(connection);
        var database = client.GetDatabase(name);
        var owners = await DiscoverAsync(database, cancellationToken);
        var conflicts = owners.Where(x => x.Value.Count > 1).ToArray();
        Console.WriteLine($"Discovered {owners.Count} permanent keys, {conflicts.Length} historical conflicts.");

        if (mode == "Discover")
        {
            if (owners.Count == 0) return 1;
            return 0;
        }

        if (mode == "Apply")
        {
            var attestation = section["Attestation"];
            if (string.IsNullOrWhiteSpace(attestation))
            {
                Console.Error.WriteLine($"{SectionName}:Attestation is required for Apply and must identify the quiesced writers.");
                return 2;
            }

            await ApplyAsync(database, owners, attestation, cancellationToken);
        }

        var verification = await VerifyAsync(database, owners, cancellationToken);
        Console.WriteLine($"Verified {verification.Checked} keys; {verification.Errors} registry errors.");
        return verification.Errors == 0 ? 0 : 1;
    }

    private static async Task<Dictionary<long, SortedSet<long>>> DiscoverAsync(IMongoDatabase database,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<long, SortedSet<long>>();
        var events = database.GetCollection<BsonDocument>("eventflow.events");
        using var cursor = await events.Find(AuthKeyHistory.BindingFilter)
            .Project(AuthKeyHistory.Projection).ToCursorAsync(cancellationToken);
        while (await cursor.MoveNextAsync(cancellationToken))
        {
            foreach (var item in cursor.Current)
            {
                if (!AuthKeyHistory.TryRead(item, out var key, out var user))
                    throw new InvalidDataException($"Invalid binding evidence at event {item["_id"]}.");
                Add(key, user);
            }
        }

        if (result.Count == 0)
            throw new InvalidDataException("No ownership history. Check the database before migration.");

        foreach (var (collection, keyField) in new[] { ("eventflow-authkeyreadmodel", "AuthKeyId"),
                     ("eventflow-devicereadmodel", "PermAuthKeyId") })
        {
            var rows = await database.GetCollection<BsonDocument>(collection).Find(FilterDefinition<BsonDocument>.Empty)
                .Project(Builders<BsonDocument>.Projection.Include(keyField).Include("UserId"))
                .ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                if (!AuthKeyHistory.TryReadLong(row, keyField, out var key) || key == 0 ||
                    !AuthKeyHistory.TryReadLong(row, "UserId", out var user) || user < 0)
                    throw new InvalidDataException($"Invalid binding in {collection}.");
                Add(key, user);
            }
        }

        void Add(long key, long user)
        {
            if (user == 0) return;
            if (!result.TryGetValue(key, out var users)) result[key] = users = [];
            users.Add(user);
        }

        return result;
    }

    private static async Task ApplyAsync(IMongoDatabase database,
        IReadOnlyDictionary<long, SortedSet<long>> owners, string attestation,
        CancellationToken cancellationToken)
    {
        var registry = database.GetCollection<BsonDocument>(RegistryCollection);
        var journal = database.GetCollection<BsonDocument>(JournalCollection);
        await registry.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("PermAuthKeyId"),
            new CreateIndexOptions { Unique = true, Name = "ux_authkey_owner_key" }), cancellationToken: cancellationToken);
        await journal.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("OperationId").Ascending("PermAuthKeyId"),
            new CreateIndexOptions { Unique = true, Name = "ux_authkey_owner_migration_key" }), cancellationToken: cancellationToken);

        var before = await ReadRegistryAsync(registry, cancellationToken);
        var prepare = new List<WriteModel<BsonDocument>>();
        var writes = new List<WriteModel<BsonDocument>>();
        var operations = new Dictionary<long, string>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var f = Builders<BsonDocument>.Filter;

        foreach (var (key, users) in owners)
        {
            var evidence = FormattableString.Invariant($"v1:{key}:{string.Join(',', users)}");
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(evidence)));
            operations.Add(key, id);
            before.TryGetValue(key, out var row);
            if (Matches(row, users)) continue;

            var next = row?.DeepClone().AsBsonDocument ?? new BsonDocument
            {
                ["PermAuthKeyId"] = key, ["FirstClaimedAt"] = now,
                ["MigrationAttestation"] = attestation
            };
            if (row != null && (users.Count == 1 || row.GetValue("State", "") != "Active"))
                continue; // unexpected owner or a stronger restriction: verify will report conflicts
            if (users.Count > 1)
            {
                next["State"] = "Quarantined";
                next["HistoricalOwners"] = new BsonArray(users.Select(x => (BsonValue)x));
                next["QuarantinedAt"] = now;
            }
            else
            {
                next["State"] = "Active";
                next["OwnerUserId"] = users.Single();
            }

            prepare.Add(new UpdateOneModel<BsonDocument>(f.Eq("OperationId", id) & f.Eq("PermAuthKeyId", key),
                Builders<BsonDocument>.Update.SetOnInsert("State", "Pending")
                    .SetOnInsert("Attestation", attestation)
                    .SetOnInsert("StartedAt", now)
                    .SetOnInsert("Before", (BsonValue?)row ?? BsonNull.Value)
                    .SetOnInsert("Expected", next)) { IsUpsert = true });
            writes.Add(row == null ? new InsertOneModel<BsonDocument>(next) :
                new ReplaceOneModel<BsonDocument>(row, next));
        }

        if (prepare.Count > 0)
        {
            await journal.BulkWriteAsync(prepare, cancellationToken: cancellationToken);
            await registry.BulkWriteAsync(writes, cancellationToken: cancellationToken);
        }
        var after = await ReadRegistryAsync(registry, cancellationToken);
        var completed = operations.Where(x => Matches(after.GetValueOrDefault(x.Key), owners[x.Key]))
            .Select(x => x.Value).ToArray();
        var done = await journal.UpdateManyAsync(f.In("OperationId", completed) & f.Eq("State", "Pending"),
            Builders<BsonDocument>.Update.Set("State", "Completed")
                .Set("CompletedAt", DateTimeOffset.UtcNow.ToUnixTimeSeconds()), cancellationToken: cancellationToken);
        Console.WriteLine($"Registry writes: {writes.Count}; journal completions: {done.ModifiedCount}.");
    }

    private static async Task<Dictionary<long, BsonDocument>> ReadRegistryAsync(
        IMongoCollection<BsonDocument> registry, CancellationToken ct) =>
        (await registry.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync(ct))
            .ToDictionary(row => row["PermAuthKeyId"].ToInt64());

    private static bool Matches(BsonDocument? row, SortedSet<long> users)
    {
        if (row == null) return false;
        var state = row.GetValue("State", "");
        if (state == "Retired") return true;
        if (state == "Quarantined")
            return row.GetValue("HistoricalOwners", BsonNull.Value) is BsonArray history &&
                   users.All(id => history.Any(x => x.IsNumeric && x.ToInt64() == id));
        return state == "Active" && users.Count == 1 &&
               AuthKeyHistory.TryReadLong(row, "OwnerUserId", out var owner) && owner == users.Single();
    }

    private static async Task<(int Checked, int Errors)> VerifyAsync(IMongoDatabase database,
        IReadOnlyDictionary<long, SortedSet<long>> owners, CancellationToken cancellationToken)
    {
        var rows = await ReadRegistryAsync(database.GetCollection<BsonDocument>(RegistryCollection), cancellationToken);
        return (owners.Count, owners.Count(x => !Matches(rows.GetValueOrDefault(x.Key), x.Value)));
    }
}
