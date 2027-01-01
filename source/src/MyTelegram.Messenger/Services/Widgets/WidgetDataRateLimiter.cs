using MongoDB.Bson;
using MongoDB.Driver;
using Microsoft.Extensions.Options;

namespace MyTelegram.Messenger.Services.Widgets;

public sealed class WidgetDataRateLimiter(
    IMongoDatabase database,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options) : ITransientDependency
{
    private const string CollectionName = "widget_data_change_windows";

    public async Task<int?> TryAcquireAsync(long botId, long widgetId, CancellationToken cancellationToken = default)
        => await AcquireAsync(botId, widgetId.ToString(), cancellationToken);

    public Task<int?> TryAcquireMessageAsync(long botId, long? widgetId, long owner, int messageId) =>
        AcquireAsync(botId, widgetId?.ToString() ?? $"message:{owner}:{messageId}", default);

    private async Task<int?> AcquireAsync(long botId, string widgetId, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var seconds = now.ToUnixTimeSeconds();
        var bucket = seconds / 60;
        var key = $"{botId}:{widgetId}:{bucket}";
        var collection = database.GetCollection<BsonDocument>(CollectionName);
        var update = Builders<BsonDocument>.Update
            .Inc("count", 1)
            .SetOnInsert("expires_at", now.AddMinutes(2).UtcDateTime);
        BsonDocument row;
        try
        {
            row = await collection.FindOneAndUpdateAsync(
                Builders<BsonDocument>.Filter.Eq("_id", key), update,
                new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After },
                cancellationToken) ?? throw new InvalidOperationException("Widget change counter was not returned.");
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            row = await collection.FindOneAndUpdateAsync(
                Builders<BsonDocument>.Filter.Eq("_id", key), update,
                new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After },
                cancellationToken) ?? throw new InvalidOperationException("Widget change counter disappeared during update.");
        }

        var limit = Math.Clamp(options.CurrentValue.WidgetData.MaxChangesPerMinutePerWidget, 1, 10_000);
        if (row.GetValue("count", 0).ToInt32() <= limit) return null;
        return Math.Max(1, 60 - (int)(seconds % 60));
    }
}
