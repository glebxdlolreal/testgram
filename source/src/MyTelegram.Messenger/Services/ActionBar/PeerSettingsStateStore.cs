using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.ActionBar;

/// <summary>
/// Per-(owner, peer) action-bar state persisted in <c>peer_settings_state</c>.
/// Complements <see cref="IPeerSettingsReadModel"/> with immediate cross-server consistency
/// between command-server and query-server for all action-bar lifecycle transitions.
/// </summary>
public sealed class PeerSettingsStateDocument
{
    public string Id { get; set; } = null!;
    public long OwnerUserId { get; set; }
    public int PeerType { get; set; }
    public long PeerId { get; set; }
    public bool BarHidden { get; set; }
    public int? BarHiddenAt { get; set; }
    public bool SpamReported { get; set; }
    public bool GeoReported { get; set; }
    public bool Autoarchived { get; set; }
    public bool Unarchived { get; set; }
    public bool ShareContactPending { get; set; }
    public bool ShareContactDismissed { get; set; }
    public int? GeoDistance { get; set; }
    public int UpdatedAt { get; set; }
}

public interface IPeerSettingsStateStore
{
    Task<PeerSettingsStateDocument?> GetAsync(long ownerUserId, Peer peer);
    Task MarkBarHiddenAsync(long ownerUserId, Peer peer, int date);
    Task MarkSpamReportedAsync(long ownerUserId, Peer peer, int date);
    Task MarkGeoReportedAsync(long ownerUserId, Peer peer, int date);
    Task MarkAutoarchivedAsync(long ownerUserId, Peer peer, int date);
    Task MarkUnarchivedAsync(long ownerUserId, Peer peer, int date);
    Task SetShareContactPendingAsync(long ownerUserId, long targetUserId, bool pending, int date);
    Task MarkShareContactAcceptedAsync(long ownerUserId, long targetUserId, int date);
    Task SetGeoDistanceAsync(long ownerUserId, long targetUserId, int? distanceMeters, int date);
    Task ClearVolatileOnOutgoingMessageAsync(long ownerUserId, Peer peer, int date);
    Task SaveReportAsync(long reporterUserId, Peer peer, string reasonType, string message, int date);
}

public sealed class PeerSettingsStateStore(IMongoDatabase mongoDatabase)
    : IPeerSettingsStateStore, ISingletonDependency
{
    public const string StateCollectionName = "peer_settings_state";
    public const string ReportsCollectionName = "peer_reports";

    private IMongoCollection<PeerSettingsStateDocument> States =>
        mongoDatabase.GetCollection<PeerSettingsStateDocument>(StateCollectionName);

    private IMongoCollection<BsonDocument> Reports =>
        mongoDatabase.GetCollection<BsonDocument>(ReportsCollectionName);

    public static string MakeId(long ownerUserId, Peer peer) =>
        $"{ownerUserId}:{(int)NormalizePeerType(peer.PeerType)}:{peer.PeerId}";

    private static PeerType NormalizePeerType(PeerType peerType) =>
        peerType == PeerType.Self ? PeerType.User : peerType;

    public async Task<PeerSettingsStateDocument?> GetAsync(long ownerUserId, Peer peer)
    {
        var id = MakeId(ownerUserId, peer);
        return await States.Find(Builders<PeerSettingsStateDocument>.Filter.Eq(p => p.Id, id))
            .FirstOrDefaultAsync();
    }

    public Task MarkBarHiddenAsync(long ownerUserId, Peer peer, int date)
    {
        var id = MakeId(ownerUserId, peer);
        var update = BaseInsertUpdate(ownerUserId, peer, date)
            .Set(p => p.BarHidden, true)
            .Set(p => p.BarHiddenAt, date)
            .Set(p => p.Autoarchived, false)
            .Set(p => p.GeoDistance, null)
            .Set(p => p.ShareContactPending, false)
            .Set(p => p.ShareContactDismissed, true);

        return States.UpdateOneAsync(
            Builders<PeerSettingsStateDocument>.Filter.Eq(p => p.Id, id),
            update,
            new UpdateOptions { IsUpsert = true });
    }

    public Task MarkSpamReportedAsync(long ownerUserId, Peer peer, int date)
    {
        var id = MakeId(ownerUserId, peer);
        var update = BaseInsertUpdate(ownerUserId, peer, date)
            .Set(p => p.SpamReported, true)
            .Set(p => p.BarHidden, true)
            .Set(p => p.BarHiddenAt, date)
            .Set(p => p.Autoarchived, false)
            .Set(p => p.GeoDistance, null);

        return States.UpdateOneAsync(
            Builders<PeerSettingsStateDocument>.Filter.Eq(p => p.Id, id),
            update,
            new UpdateOptions { IsUpsert = true });
    }

    public Task MarkGeoReportedAsync(long ownerUserId, Peer peer, int date)
    {
        var id = MakeId(ownerUserId, peer);
        var update = BaseInsertUpdate(ownerUserId, peer, date)
            .Set(p => p.GeoReported, true);

        return States.UpdateOneAsync(
            Builders<PeerSettingsStateDocument>.Filter.Eq(p => p.Id, id),
            update,
            new UpdateOptions { IsUpsert = true });
    }

    public Task MarkAutoarchivedAsync(long ownerUserId, Peer peer, int date)
    {
        var id = MakeId(ownerUserId, peer);
        var update = BaseInsertUpdate(ownerUserId, peer, date)
            .Set(p => p.Autoarchived, true)
            .Set(p => p.Unarchived, false);

        return States.UpdateOneAsync(
            Builders<PeerSettingsStateDocument>.Filter.Eq(p => p.Id, id),
            update,
            new UpdateOptions { IsUpsert = true });
    }

    public Task MarkUnarchivedAsync(long ownerUserId, Peer peer, int date)
    {
        var id = MakeId(ownerUserId, peer);
        var update = BaseInsertUpdate(ownerUserId, peer, date)
            .Set(p => p.Autoarchived, false)
            .Set(p => p.Unarchived, true)
            .Set(p => p.GeoDistance, null);

        return States.UpdateOneAsync(
            Builders<PeerSettingsStateDocument>.Filter.Eq(p => p.Id, id),
            update,
            new UpdateOptions { IsUpsert = true });
    }

    public Task SetShareContactPendingAsync(long ownerUserId, long targetUserId, bool pending, int date)
    {
        var peer = new Peer(PeerType.User, targetUserId);
        var id = MakeId(ownerUserId, peer);
        var update = BaseInsertUpdate(ownerUserId, peer, date)
            .Set(p => p.ShareContactPending, pending);

        if (pending)
        {
            update = update.Set(p => p.ShareContactDismissed, false);
        }

        return States.UpdateOneAsync(
            Builders<PeerSettingsStateDocument>.Filter.Eq(p => p.Id, id),
            update,
            new UpdateOptions { IsUpsert = true });
    }

    public Task MarkShareContactAcceptedAsync(long ownerUserId, long targetUserId, int date)
    {
        var peer = new Peer(PeerType.User, targetUserId);
        var id = MakeId(ownerUserId, peer);
        var update = BaseInsertUpdate(ownerUserId, peer, date)
            .Set(p => p.ShareContactPending, false)
            .Set(p => p.ShareContactDismissed, true);

        return States.UpdateOneAsync(
            Builders<PeerSettingsStateDocument>.Filter.Eq(p => p.Id, id),
            update,
            new UpdateOptions { IsUpsert = true });
    }

    public Task SetGeoDistanceAsync(long ownerUserId, long targetUserId, int? distanceMeters, int date)
    {
        var peer = new Peer(PeerType.User, targetUserId);
        var id = MakeId(ownerUserId, peer);
        var update = BaseInsertUpdate(ownerUserId, peer, date)
            .Set(p => p.GeoDistance, distanceMeters);

        return States.UpdateOneAsync(
            Builders<PeerSettingsStateDocument>.Filter.Eq(p => p.Id, id),
            update,
            new UpdateOptions { IsUpsert = true });
    }

    public Task ClearVolatileOnOutgoingMessageAsync(long ownerUserId, Peer peer, int date)
    {
        var id = MakeId(ownerUserId, peer);
        var update = BaseInsertUpdate(ownerUserId, peer, date)
            .Set(p => p.Autoarchived, false)
            .Set(p => p.GeoDistance, null);

        return States.UpdateOneAsync(
            Builders<PeerSettingsStateDocument>.Filter.Eq(p => p.Id, id),
            update,
            new UpdateOptions { IsUpsert = true });
    }

    public Task SaveReportAsync(long reporterUserId, Peer peer, string reasonType, string message, int date)
    {
        var doc = new BsonDocument
        {
            ["ReporterUserId"] = reporterUserId,
            ["PeerType"] = (int)NormalizePeerType(peer.PeerType),
            ["PeerId"] = peer.PeerId,
            ["Reason"] = reasonType,
            ["Message"] = message ?? string.Empty,
            ["Date"] = date
        };

        return Reports.InsertOneAsync(doc);
    }

    private static UpdateDefinition<PeerSettingsStateDocument> BaseInsertUpdate(long ownerUserId, Peer peer, int date) =>
        Builders<PeerSettingsStateDocument>.Update
            .SetOnInsert(p => p.OwnerUserId, ownerUserId)
            .SetOnInsert(p => p.PeerType, (int)NormalizePeerType(peer.PeerType))
            .SetOnInsert(p => p.PeerId, peer.PeerId)
            .Set(p => p.UpdatedAt, date);
}
