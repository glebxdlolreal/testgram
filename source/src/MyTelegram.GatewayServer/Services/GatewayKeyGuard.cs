using System.Buffers.Binary;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.GatewayServer.Services;

public interface IGatewayKeyGuard
{
    // Empty = allow. Transport errors are little-endian signed int32.
    ReadOnlyMemory<byte> Check(long authKeyId);
}

internal static class GatewayKeyGuardExtensions
{
    public static ReadOnlyMemory<byte> CheckResponse(this IGatewayKeyGuard guard, EncryptedMessageResponse response)
    {
        var error = guard.Check(response.AuthKeyId);
        if (!error.IsEmpty || response.Data.Length < sizeof(long)) return error;
        var packetKey = BinaryPrimitives.ReadInt64LittleEndian(response.Data.Span);
        return packetKey == response.AuthKeyId ? error : guard.Check(packetKey);
    }
}

internal sealed class KeyHistory
{
    private readonly Dictionary<long, (long Parent, long Sequence)> _bindings = [];
    private readonly Dictionary<long, long> _revoked = [];
    private readonly HashSet<long> _invalid = [];

    public void Observe(long parent, long temp, long sequence, bool revoke)
    {
        if (parent == 0 || sequence <= 0)
            throw new InvalidDataException("Invalid authorization event");

        if (revoke)
        {
            _revoked[parent] = Math.Max(sequence, _revoked.GetValueOrDefault(parent));
            if (temp != 0 && temp != parent) _invalid.Add(temp);
            return;
        }

        if (temp == 0 || temp == parent)
            throw new InvalidDataException("Invalid temporary key binding");

        // Compare within one aggregate, not by event insertion time. Replay can
        // overlap or arrive out of order. Never revive a pre-logout alias.
        if (_bindings.TryGetValue(temp, out var first))
        {
            if (first.Parent != parent) _invalid.Add(temp);
            sequence = Math.Min(first.Sequence, sequence);
        }
        _bindings[temp] = (parent, sequence);
    }

    public HashSet<long> Denied(IEnumerable<long> restricted)
    {
        var denied = new HashSet<long>(restricted);
        denied.UnionWith(_invalid);
        foreach (var (temp, binding) in _bindings)
        {
            if (denied.Contains(binding.Parent) || binding.Sequence <= _revoked.GetValueOrDefault(binding.Parent))
                denied.Add(temp);
        }
        return denied;
    }
}

internal sealed class GatewayKeyGuard(IMongoDatabase database, TimeProvider clock, ILogger<GatewayKeyGuard> logger)
    : BackgroundService, IGatewayKeyGuard
{
    private static readonly byte[] UnknownKey = [0x6c, 0xfe, 0xff, 0xff]; // -404
    private static readonly byte[] Unavailable = [0x09, 0xfe, 0xff, 0xff]; // -503
    private sealed record Snapshot(HashSet<long> Denied, long Timestamp);
    private volatile Snapshot? _current;
    private KeyHistory _history = new();
    private long _watermark;
    private long _lastReplay;

    public ReadOnlyMemory<byte> Check(long authKeyId)
    {
        var snapshot = _current;
        if (snapshot == null || clock.GetElapsedTime(snapshot.Timestamp) > TimeSpan.FromSeconds(5))
            return Unavailable;
        return snapshot.Denied.Contains(authKeyId) ? UnknownKey : ReadOnlyMemory<byte>.Empty;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await RefreshAsync(cancellationToken);
        logger.LogInformation("Gateway revocation filter ready: {Count} restricted key IDs", _current!.Denied.Count);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        var failed = false;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await RefreshAsync(stoppingToken);
                if (failed) logger.LogInformation("Gateway revocation filter recovered");
                failed = false;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // Driver exceptions may contain documents with key material.
                if (!failed) logger.LogError("Gateway revocation refresh failed: {Error}", ex.GetType().Name);
                failed = true;
            }
        }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        var now = clock.GetTimestamp();
        var events = database.GetCollection<BsonDocument>("eventflow.events");
        var f = Builders<BsonDocument>.Filter;
        var fields = Builders<BsonDocument>.Projection;
        var last = await events.Find(f.Empty).SortByDescending(x => x["_id"])
            .Project(fields.Include("_id")).FirstOrDefaultAsync(ct);
        var high = last?["_id"].ToInt64() ?? 0;
        if (high < _watermark) throw new InvalidDataException("Authorization history regressed");

        // Read the indexed aggregate range on startup and periodically reconcile
        // delayed inserts. Between replays use the global event ID index.
        var replay = _current == null || clock.GetElapsedTime(_lastReplay) >= TimeSpan.FromMinutes(5);
        var history = replay ? new KeyHistory() : _history;
        var range = f.Gte("AggregateId", "authkey-") & f.Lt("AggregateId", "authkey.");
        var filter = range & f.Regex("Metadata", new BsonRegularExpression(
            "BindTempAuthKeyToPermanentAuthKeyEvent|AuthKeyUnRegisteredEvent"));
        if (!replay) filter &= f.Gt("_id", _watermark - 128) & f.Lte("_id", high);
        var options = new FindOptions { Hint = replay ? "AggregateId_1_AggregateSequenceNumber_1" : "_id_" };
        using var cursor = await events.Find(filter, options)
            .Project(fields.Include("AggregateSequenceNumber").Include("Data").Include("Metadata"))
            .ToCursorAsync(ct);
        while (await cursor.MoveNextAsync(ct))
        {
            foreach (var row in cursor.Current)
            {
                using var metadata = JsonDocument.Parse(row["Metadata"].AsString);
                var name = metadata.RootElement.GetProperty("event_name").GetString();
                if (name is not ("BindTempAuthKeyToPermanentAuthKeyEvent" or "AuthKeyUnRegisteredEvent")) continue;
                using var payload = JsonDocument.Parse(row["Data"].AsString);
                var data = payload.RootElement;
                history.Observe(data.GetProperty("PermAuthKeyId").GetInt64(),
                    data.TryGetProperty("TempAuthKeyId", out var temp) ? temp.GetInt64() : 0,
                    row["AggregateSequenceNumber"].ToInt64(), name == "AuthKeyUnRegisteredEvent");
            }
        }

        var restricted = await database.GetCollection<BsonDocument>("authkey-owner-registry")
            .Find(f.Ne("State", "Active")).Project(fields.Include("PermAuthKeyId")).ToListAsync(ct);
        var denied = history.Denied(restricted.Select(row => row["PermAuthKeyId"].ToInt64()));
        _current = new Snapshot(denied, now);
        _history = history;
        _watermark = high;
        if (replay) _lastReplay = now;
    }
}
