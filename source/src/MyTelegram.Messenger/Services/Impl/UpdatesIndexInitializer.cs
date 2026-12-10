using Microsoft.Extensions.Hosting;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Impl;

/// <summary>
/// Idempotently ensures the compound MongoDB indexes backing ordered <c>updates.getDifference</c>,
/// <c>updates.getChannelDifference</c>, and per-auth-key cursor lookups exist at QueryServer startup.
/// </summary>
public sealed class UpdatesIndexInitializer(
    IMongoDatabase database,
    ILogger<UpdatesIndexInitializer> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var updates = database.GetCollection<BsonDocument>("eventflow-updatesreadmodel");
            await updates.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<BsonDocument>(
                    Builders<BsonDocument>.IndexKeys.Ascending("OwnerPeerId").Ascending("Pts"),
                    new CreateIndexOptions { Name = "idx_updates_owner_pts", Background = true }),
                new CreateIndexModel<BsonDocument>(
                    Builders<BsonDocument>.IndexKeys.Ascending("OwnerPeerId").Ascending("GlobalSeqNo"),
                    new CreateIndexOptions { Name = "idx_updates_owner_seq", Background = true })
            ], cancellationToken).ConfigureAwait(false);

            var ptsAuthKey = database.GetCollection<BsonDocument>("eventflow-ptsforauthkeyidreadmodel");
            await ptsAuthKey.Indexes.CreateOneAsync(
                new CreateIndexModel<BsonDocument>(
                    Builders<BsonDocument>.IndexKeys.Ascending("PeerId").Ascending("PermAuthKeyId"),
                    new CreateIndexOptions { Name = "idx_pts_authkey_peer_perm", Background = true }),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to ensure updates compound indexes at startup");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
