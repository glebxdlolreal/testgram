using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Channels;

/// <summary>
/// Tracks each member's most recent send timestamp per supergroup so <c>channels.toggleSlowMode</c>
/// (<c>420 SLOWMODE_WAIT_%d</c>) and <c>channelFull.slowmode_next_send_date</c> work per user instead
/// of sharing a single channel-wide last-sender field.
/// See https://corefork.telegram.org/method/channels.toggleSlowMode
/// </summary>
public interface ISlowModeTracker
{
    Task<int> GetLastSendDateAsync(long channelId, long userId, CancellationToken cancellationToken = default);

    Task<int> GetWaitSecondsAsync(long channelId, long userId, int slowModeSeconds, int now,
        CancellationToken cancellationToken = default);

    Task RecordSendAsync(long channelId, long userId, int date, CancellationToken cancellationToken = default);
}

public sealed class SlowModeTracker(IMongoDatabase mongoDatabase) : ISlowModeTracker, ITransientDependency
{
    public const string CollectionName = "channel_slowmode_sends";

    private IMongoCollection<BsonDocument> Collection =>
        mongoDatabase.GetCollection<BsonDocument>(CollectionName);

    public static string DocumentId(long channelId, long userId) => $"{channelId}:{userId}";

    public async Task<int> GetLastSendDateAsync(long channelId, long userId,
        CancellationToken cancellationToken = default)
    {
        var doc = await Collection
            .Find(Builders<BsonDocument>.Filter.Eq("_id", DocumentId(channelId, userId)))
            .FirstOrDefaultAsync(cancellationToken);

        if (doc == null || !doc.TryGetValue("LastSendDate", out var value) || value.IsBsonNull)
        {
            return 0;
        }

        return value.BsonType switch
        {
            BsonType.Int32 => value.AsInt32,
            BsonType.Int64 => (int)value.AsInt64,
            BsonType.Double => (int)value.AsDouble,
            _ => 0
        };
    }

    public async Task<int> GetWaitSecondsAsync(long channelId, long userId, int slowModeSeconds, int now,
        CancellationToken cancellationToken = default)
    {
        if (slowModeSeconds <= 0)
        {
            return 0;
        }

        var lastSendDate = await GetLastSendDateAsync(channelId, userId, cancellationToken);
        if (lastSendDate <= 0)
        {
            return 0;
        }

        var nextSendDate = lastSendDate + slowModeSeconds;
        return Math.Max(0, nextSendDate - now);
    }

    public Task RecordSendAsync(long channelId, long userId, int date,
        CancellationToken cancellationToken = default)
    {
        var update = Builders<BsonDocument>.Update
            .Set("ChannelId", channelId)
            .Set("UserId", userId)
            .Set("LastSendDate", date);

        return Collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", DocumentId(channelId, userId)),
            update,
            new UpdateOptions { IsUpsert = true },
            cancellationToken);
    }
}
