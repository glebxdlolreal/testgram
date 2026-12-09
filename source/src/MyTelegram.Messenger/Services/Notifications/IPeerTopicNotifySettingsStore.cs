using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Notifications;

public sealed class PeerTopicNotifySettingsDocument
{
    [BsonId]
    public string Id { get; set; } = null!;

    public long UserId { get; set; }
    public PeerType PeerType { get; set; }
    public long PeerId { get; set; }
    public int TopMsgId { get; set; }
    public PeerNotifySettings Settings { get; set; } = PeerNotifySettings.DefaultSettings;
    public long UpdatedAt { get; set; }

    public static string BuildId(long userId, PeerType peerType, long peerId, int topMsgId) =>
        $"{userId}:{(int)peerType}:{peerId}:{topMsgId}";
}

/// <summary>
/// Per-forum-topic notification settings store (<c>peer_topic_notify_settings</c>) for
/// <c>inputNotifyForumTopic</c> in <c>account.getNotifySettings</c>, <c>account.updateNotifySettings</c>,
/// <c>account.getNotifyExceptions</c>, and <c>account.resetNotifySettings</c>.
/// </summary>
public interface IPeerTopicNotifySettingsStore
{
    Task<PeerNotifySettings?> GetAsync(long userId, PeerType peerType, long peerId, int topMsgId, CancellationToken cancellationToken = default);
    Task<PeerNotifySettings> UpsertAsync(long userId, PeerType peerType, long peerId, int topMsgId, Func<PeerNotifySettings, PeerNotifySettings> merge, CancellationToken cancellationToken = default);
    Task<List<PeerTopicNotifySettingsDocument>> GetAllForUserAsync(long userId, PeerType? peerType = null, long? peerId = null, CancellationToken cancellationToken = default);
    Task<List<PeerTopicNotifySettingsDocument>> DeleteAllForUserAsync(long userId, CancellationToken cancellationToken = default);
}

public sealed class PeerTopicNotifySettingsStore(IMongoDatabase database)
    : IPeerTopicNotifySettingsStore, ISingletonDependency
{
    private const string CollectionName = "peer_topic_notify_settings";

    private IMongoCollection<PeerTopicNotifySettingsDocument> Collection =>
        database.GetCollection<PeerTopicNotifySettingsDocument>(CollectionName);

    public async Task<PeerNotifySettings?> GetAsync(long userId, PeerType peerType, long peerId, int topMsgId, CancellationToken cancellationToken = default)
    {
        var id = PeerTopicNotifySettingsDocument.BuildId(userId, peerType, peerId, topMsgId);
        var doc = await Collection.Find(p => p.Id == id).FirstOrDefaultAsync(cancellationToken);
        return doc?.Settings;
    }

    public async Task<PeerNotifySettings> UpsertAsync(
        long userId,
        PeerType peerType,
        long peerId,
        int topMsgId,
        Func<PeerNotifySettings, PeerNotifySettings> merge,
        CancellationToken cancellationToken = default)
    {
        var id = PeerTopicNotifySettingsDocument.BuildId(userId, peerType, peerId, topMsgId);
        var existing = await Collection.Find(p => p.Id == id).FirstOrDefaultAsync(cancellationToken);
        var current = existing?.Settings ?? PeerNotifySettings.DefaultSettings;
        var next = merge(current);

        var doc = new PeerTopicNotifySettingsDocument
        {
            Id = id,
            UserId = userId,
            PeerType = peerType,
            PeerId = peerId,
            TopMsgId = topMsgId,
            Settings = next,
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };

        await Collection.ReplaceOneAsync(p => p.Id == id, doc, new ReplaceOptions { IsUpsert = true }, cancellationToken);
        return next;
    }

    public async Task<List<PeerTopicNotifySettingsDocument>> GetAllForUserAsync(
        long userId,
        PeerType? peerType = null,
        long? peerId = null,
        CancellationToken cancellationToken = default)
    {
        var filters = new List<FilterDefinition<PeerTopicNotifySettingsDocument>>
        {
            Builders<PeerTopicNotifySettingsDocument>.Filter.Eq(p => p.UserId, userId)
        };
        if (peerType.HasValue)
        {
            filters.Add(Builders<PeerTopicNotifySettingsDocument>.Filter.Eq(p => p.PeerType, peerType.Value));
        }

        if (peerId.HasValue)
        {
            filters.Add(Builders<PeerTopicNotifySettingsDocument>.Filter.Eq(p => p.PeerId, peerId.Value));
        }

        return await Collection.Find(Builders<PeerTopicNotifySettingsDocument>.Filter.And(filters)).ToListAsync(cancellationToken);
    }

    public async Task<List<PeerTopicNotifySettingsDocument>> DeleteAllForUserAsync(long userId, CancellationToken cancellationToken = default)
    {
        var existing = await Collection.Find(p => p.UserId == userId).ToListAsync(cancellationToken);
        if (existing.Count > 0)
        {
            await Collection.DeleteManyAsync(p => p.UserId == userId, cancellationToken);
        }

        return existing;
    }
}
