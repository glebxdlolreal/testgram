using MongoDB.Driver;

namespace MyTelegram.Messenger.Services;

public sealed record ChannelWatch(string Id, long ChannelId, long UserId, long Key, DateTime Expires)
{
    public const string Collection = "channel_difference_watches";

    public static Task RegisterAsync(IMongoDatabase db, IRequestInput input, long channelId)
    {
        var watch = new ChannelWatch($"{channelId}:{input.UserId}:{input.PermAuthKeyId}", channelId,
            input.UserId, input.PermAuthKeyId, DateTime.UtcNow.AddSeconds(60));
        return db.GetCollection<ChannelWatch>(Collection).ReplaceOneAsync(x => x.Id == watch.Id, watch,
            new ReplaceOptions { IsUpsert = true });
    }
}
