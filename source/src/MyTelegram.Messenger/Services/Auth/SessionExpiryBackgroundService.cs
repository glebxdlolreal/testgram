using Microsoft.Extensions.Hosting;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Device;
using MyTelegram.Messenger.Services.ApiApps;

namespace MyTelegram.Messenger.Services.Auth;

/// <summary>
/// Periodically revokes inactive user sessions whose age since <c>DateActive</c> (falling back to <c>DateCreated</c>)
/// exceeds the account's configured <c>AuthorizationTtlDays</c> (<c>account.setAuthorizationTTL</c>, default 180 days).
/// </summary>
public sealed class SessionExpiryBackgroundService(
    IMongoDatabase database,
    IAuthorizationTtlStore authorizationTtlStore,
    ICommandBus commandBus,
    IEventBus eventBus,
    ILogger<SessionExpiryBackgroundService> logger) : BackgroundService
{
    private const string DeviceCollectionName = "eventflow-devicereadmodel";
    private static readonly TimeSpan SweepInterval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SweepInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepExpiredSessionsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Session expiry sweep failed");
            }

            try
            {
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task<int> SweepExpiredSessionsAsync(CancellationToken cancellationToken = default)
    {
        var collection = database.GetCollection<BsonDocument>(DeviceCollectionName);
        var activeDocs = await collection
            .Find(Builders<BsonDocument>.Filter.Eq("IsActive", true))
            .Project(Builders<BsonDocument>.Projection
                .Include("UserId")
                .Include("PermAuthKeyId")
                .Include("TempAuthKeyId")
                .Include("DateActive")
                .Include("DateCreated"))
            .ToListAsync(cancellationToken);

        if (activeDocs.Count == 0)
        {
            return 0;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var ttlCache = new Dictionary<long, long>();
        var revokedByUser = new Dictionary<long, List<long>>();
        var revokedCount = 0;

        foreach (var doc in activeDocs)
        {
            var userId = ReadInt64(doc, "UserId");
            var permAuthKeyId = ReadInt64(doc, "PermAuthKeyId");
            var tempAuthKeyId = ReadInt64(doc, "TempAuthKeyId");
            if (userId <= 0 || permAuthKeyId == 0)
            {
                continue;
            }

            var dateActive = ReadInt64(doc, "DateActive");
            var dateCreated = ReadInt64(doc, "DateCreated");
            var lastActivity = Math.Max(dateActive, dateCreated);
            if (lastActivity <= 0)
            {
                continue;
            }

            if (!ttlCache.TryGetValue(userId, out var ttlSeconds))
            {
                var ttlDays = await authorizationTtlStore.GetTtlDaysAsync(userId, cancellationToken);
                ttlSeconds = (long)ttlDays * 86400L;
                ttlCache[userId] = ttlSeconds;
            }

            if (now - lastActivity <= ttlSeconds)
            {
                continue;
            }

            try
            {
                await commandBus.PublishAsync(
                    new UnRegisterDeviceForAuthKeyCommand(
                        DeviceId.Create(permAuthKeyId),
                        permAuthKeyId,
                        tempAuthKeyId),
                    cancellationToken);

                if (!revokedByUser.TryGetValue(userId, out var keys))
                {
                    keys = [];
                    revokedByUser[userId] = keys;
                }

                keys.Add(permAuthKeyId);
                revokedCount++;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to revoke expired session {PermAuthKeyId} for user {UserId}",
                    permAuthKeyId, userId);
            }
        }

        foreach (var (userId, authKeyIds) in revokedByUser)
        {
            await eventBus.PublishAsync(new SessionRevokedEvent(0, userId, authKeyIds));
        }

        if (revokedCount > 0)
        {
            logger.LogInformation("Revoked {Count} expired inactive sessions across {Users} accounts",
                revokedCount, revokedByUser.Count);
        }

        return revokedCount;
    }

    private static long ReadInt64(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var value) || !value.IsNumeric)
        {
            return 0;
        }

        return value.BsonType switch
        {
            BsonType.Int64 => value.AsInt64,
            BsonType.Int32 => value.AsInt32,
            BsonType.Double => (long)value.AsDouble,
            _ => 0
        };
    }
}
