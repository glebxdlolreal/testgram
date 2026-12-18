using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Device;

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

    public static async Task<int> RunAsync(IServiceProvider services, IConfigurationSection section,
        CancellationToken cancellationToken = default)
    {
        var mode = section["Mode"];
        if (mode is not ("Discover" or "Apply" or "Verify"))
        {
            Console.Error.WriteLine($"{SectionName}:Mode must be Discover, Apply or Verify, got '{mode}'.");
            return 2;
        }

        var database = services.GetRequiredService<IMongoDatabase>();
        var owners = await DiscoverAsync(database, cancellationToken);
        var conflicts = owners.Where(x => x.Value.Count > 1).ToArray();
        Console.WriteLine($"Discovered {owners.Count} permanent keys, {conflicts.Length} historical conflicts.");

        if (mode == "Discover")
        {
            PrintSummary(owners);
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
        using var cursor = await events.Find(Builders<BsonDocument>.Filter.Empty)
            .Project(Builders<BsonDocument>.Projection.Include("AggregateId").Include("Metadata").Include("Data"))
            .ToCursorAsync(cancellationToken);

        while (await cursor.MoveNextAsync(cancellationToken))
        {
            foreach (var item in cursor.Current)
            {
                var metadata = item.GetValue("Metadata", "").AsString;
                var eventName = ReadEventName(metadata);
                if (eventName is not ("DeviceCreatedEvent" or "BindUidToDeviceEvent" or "BindUserIdToAuthKeyEvent"))
                    continue;

                if (!TryReadData(item.GetValue("Data", BsonNull.Value), out var data))
                    throw new InvalidDataException($"Unreadable {eventName} payload in eventflow history.");

                if (!TryReadLong(data, "PermAuthKeyId", out var permAuthKeyId) || permAuthKeyId == 0)
                {
                    if (eventName == "DeviceCreatedEvent")
                        throw new InvalidDataException("DeviceCreatedEvent is missing PermAuthKeyId.");
                    continue;
                }

                if (eventName == "DeviceCreatedEvent" &&
                    !TryReadAggregateKey(item.GetValue("AggregateId", "").AsString, permAuthKeyId))
                    throw new InvalidDataException("DeviceCreatedEvent aggregate does not match PermAuthKeyId.");

                if (TryReadLong(data, "UserId", out var userId) && userId > 0)
                {
                    if (!result.TryGetValue(permAuthKeyId, out var users))
                        result[permAuthKeyId] = users = [];
                    users.Add(userId);
                }
            }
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

        var operationId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(attestation))).ToLowerInvariant();

        foreach (var (key, users) in owners)
        {
            var journalFilter = Builders<BsonDocument>.Filter.Eq("OperationId", operationId) &
                Builders<BsonDocument>.Filter.Eq("PermAuthKeyId", key);
            await journal.UpdateOneAsync(journalFilter,
                Builders<BsonDocument>.Update.SetOnInsert("OperationId", operationId)
                    .SetOnInsert("PermAuthKeyId", key)
                    .SetOnInsert("State", "Pending")
                    .SetOnInsert("Attestation", attestation)
                    .SetOnInsert("StartedAt", DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                new UpdateOptions { IsUpsert = true }, cancellationToken);

            var filter = Builders<BsonDocument>.Filter.Eq("PermAuthKeyId", key);
            var update = Builders<BsonDocument>.Update
                .SetOnInsert("PermAuthKeyId", key)
                .SetOnInsert("FirstClaimedAt", DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                .SetOnInsert("MigrationAttestation", attestation);
            if (users.Count > 1)
            {
                update = update.Set("State", "Quarantined")
                    .Set("HistoricalOwners", new BsonArray(users.Select(userId => BsonValue.Create(userId))))
                    .Set("QuarantinedAt", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            }
            else
            {
                update = update.SetOnInsert("OwnerUserId", users.Single())
                    .SetOnInsert("State", "Active");
            }

            await registry.UpdateOneAsync(filter, update, new UpdateOptions { IsUpsert = true }, cancellationToken);
            await journal.UpdateOneAsync(journalFilter,
                Builders<BsonDocument>.Update.Set("State", "Completed")
                    .Set("CompletedAt", DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                cancellationToken: cancellationToken);
        }
    }

    private static async Task<(int Checked, int Errors)> VerifyAsync(IMongoDatabase database,
        IReadOnlyDictionary<long, SortedSet<long>> owners, CancellationToken cancellationToken)
    {
        var registry = database.GetCollection<BsonDocument>(RegistryCollection);
        var errors = 0;
        foreach (var (key, users) in owners)
        {
            var row = await registry.Find(Builders<BsonDocument>.Filter.Eq("PermAuthKeyId", key))
                .FirstOrDefaultAsync(cancellationToken);
            var state = row?.GetValue("State", "").AsString;
            var valid = users.Count > 1
                ? state == "Quarantined"
                : state == "Active" && TryReadLong(row!, "OwnerUserId", out var owner) && owner == users.Single();
            if (!valid)
            {
                errors++;
                Console.Error.WriteLine($"registry mismatch for key {key}: owners={string.Join(',', users)} state={state ?? "missing"}");
            }
        }

        return (owners.Count, errors);
    }

    private static void PrintSummary(IReadOnlyDictionary<long, SortedSet<long>> owners)
    {
        foreach (var (key, users) in owners.Where(x => x.Value.Count > 1).OrderBy(x => x.Key))
            Console.WriteLine($"quarantine key={key} owners={string.Join(',', users)}");
    }

    private static string ReadEventName(string metadata)
    {
        try
        {
            using var json = JsonDocument.Parse(metadata);
            return json.RootElement.TryGetProperty("event_name", out var name) ? name.GetString() ?? "" : "";
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Malformed EventFlow metadata.");
        }
    }

    private static bool TryReadData(BsonValue value, out BsonDocument data)
    {
        if (value.IsBsonDocument)
        {
            data = value.AsBsonDocument;
            return true;
        }

        if (value.IsString)
        {
            try
            {
                data = BsonDocument.Parse(value.AsString);
                return true;
            }
            catch (FormatException)
            {
            }
        }

        data = null!;
        return false;
    }

    private static bool TryReadLong(BsonDocument data, string name, out long value)
    {
        if (!data.TryGetValue(name, out var raw))
        {
            value = 0;
            return false;
        }

        try
        {
            value = raw.ToInt64();
            return true;
        }
        catch (InvalidCastException)
        {
            value = 0;
            return false;
        }
    }

    private static bool TryReadAggregateKey(string aggregateId, long key) =>
        aggregateId == DeviceId.Create(key).Value;
}
