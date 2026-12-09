using System.Text.Json;
using JsonSerializer = System.Text.Json.JsonSerializer;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Help;

[BsonIgnoreExtraElements]
internal sealed class AppLogDocument
{
    [BsonId]
    public ObjectId Id { get; set; } = ObjectId.GenerateNewId();

    public long UserId { get; set; }
    public long AuthKeyId { get; set; }
    public string ClientIp { get; set; } = string.Empty;
    public double EventTime { get; set; }
    public string Type { get; set; } = string.Empty;
    public long Peer { get; set; }
    public string? DataJson { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpireAt { get; set; }
}

/// <summary>
/// Saves logs of application on the server.
/// <para><c>See <a href="https://corefork.telegram.org/method/help.saveAppLog"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class SaveAppLogHandler(IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Help.RequestSaveAppLog, IBool>
{
    public const string CollectionName = "app_logs";
    private const int MaxEventsPerCall = 200;
    private static readonly TimeSpan LogTtl = TimeSpan.FromDays(30);
    private static volatile bool _ttlIndexCreated;

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Help.RequestSaveAppLog obj)
    {
        if (obj.Events == null || obj.Events.Count == 0)
        {
            return new TBoolTrue();
        }

        var collection = mongoDatabase.GetCollection<AppLogDocument>(CollectionName);
        await EnsureTtlIndexAsync(collection);

        var nowUtc = DateTime.UtcNow;
        var expireAt = nowUtc.Add(LogTtl);
        var docs = new List<AppLogDocument>(Math.Min(obj.Events.Count, MaxEventsPerCall));

        foreach (var ev in obj.Events.Take(MaxEventsPerCall))
        {
            if (ev is not TInputAppEvent appEvent)
            {
                continue;
            }

            docs.Add(new AppLogDocument
            {
                UserId = input.UserId,
                AuthKeyId = input.PermAuthKeyId,
                ClientIp = input.ClientIp ?? string.Empty,
                EventTime = appEvent.Time,
                Type = appEvent.Type ?? string.Empty,
                Peer = appEvent.Peer,
                DataJson = SerializeJsonValue(appEvent.Data),
                CreatedAt = nowUtc,
                ExpireAt = expireAt
            });
        }

        if (docs.Count > 0)
        {
            await collection.InsertManyAsync(docs);
        }

        return new TBoolTrue();
    }

    private static async Task EnsureTtlIndexAsync(IMongoCollection<AppLogDocument> collection)
    {
        if (_ttlIndexCreated)
        {
            return;
        }

        try
        {
            var index = new CreateIndexModel<AppLogDocument>(
                Builders<AppLogDocument>.IndexKeys.Ascending(x => x.ExpireAt),
                new CreateIndexOptions { Name = "app_logs_expire_at_ttl", ExpireAfter = TimeSpan.Zero });
            await collection.Indexes.CreateOneAsync(index);
            _ttlIndexCreated = true;
        }
        catch
        {
            // Do not fail logging on transient index creation errors.
        }
    }

    private static string? SerializeJsonValue(IJSONValue? value)
    {
        if (value == null)
        {
            return null;
        }

        return JsonSerializer.Serialize(ToClrObject(value));
    }

    private static object? ToClrObject(IJSONValue value) => value switch
    {
        TJsonNull => null,
        TJsonBool b => b.Value,
        TJsonNumber n => n.Value,
        TJsonString s => s.Value,
        TJsonArray a => a.Value.Select(ToClrObject).ToList(),
        TJsonObject o => o.Value.OfType<TJsonObjectValue>().ToDictionary(k => k.Key, k => ToClrObject(k.Value)),
        _ => null
    };
}
