using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Impl;

namespace MyTelegram.Messenger.Services.AppConfig;

/// <summary>
/// Pushes <c>updateConfig</c> (<see cref="TUpdateConfig"/>) to all active non-bot users whenever
/// the effective shared <c>help.getAppConfig</c> hash changes — either on startup after a deploy
/// or <c>.env</c> change, or at runtime on hot configuration reload.
/// <para>
/// The last broadcast hash is persisted atomically in MongoDB collection <c>app_config_state</c>
/// so restarts with an unchanged configuration never spam clients, and multiple replicas never
/// double-broadcast the same change.
/// </para>
/// </summary>
public sealed class AppConfigBroadcastBackgroundService(
    IAppConfigHelper appConfigHelper,
    IMongoDatabase mongoDatabase,
    IObjectMessageSender objectMessageSender,
    IConfiguration configuration,
    ILogger<AppConfigBroadcastBackgroundService> logger) : BackgroundService
{
    public const string StateCollectionName = "app_config_state";
    public const string StateDocumentId = "global_app_config";
    private const string DeviceCollectionName = "eventflow-devicereadmodel";
    private const int BatchSize = 50;

    private readonly Channel<int> _hashChanges = Channel.CreateBounded<int>(
        new BoundedChannelOptions(8)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IsBroadcastEnabled())
        {
            logger.LogInformation("AppConfig updateConfig broadcast is disabled via {Section}:{Key}",
                AppConfigHelper.SectionName, AppConfigHelper.BroadcastOnChangeKey);
            return;
        }

        appConfigHelper.ConfigChanged += OnConfigChanged;
        try
        {
            var delaySeconds = GetBroadcastDelaySeconds();
            if (delaySeconds > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), stoppingToken);
            }

            await BroadcastIfHashChangedAsync(appConfigHelper.GetAppConfigHash(), stoppingToken);

            await foreach (var newHash in _hashChanges.Reader.ReadAllAsync(stoppingToken))
            {
                await BroadcastIfHashChangedAsync(newHash, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            appConfigHelper.ConfigChanged -= OnConfigChanged;
        }
    }

    private void OnConfigChanged(int newHash)
    {
        _hashChanges.Writer.TryWrite(newHash);
    }

    /// <summary>
    /// Compares <paramref name="currentHash"/> against the last persisted hash in MongoDB and, if
    /// different, broadcasts <see cref="TUpdateConfig"/> to every active non-bot user.
    /// Returns the number of notified users, or <c>0</c> if this hash was already broadcast.
    /// </summary>
    internal async Task<int> BroadcastIfHashChangedAsync(int currentHash, CancellationToken cancellationToken = default)
    {
        if (currentHash == 0)
        {
            return 0;
        }

        try
        {
            if (!await TryClaimHashForBroadcastAsync(currentHash, cancellationToken))
            {
                logger.LogDebug("AppConfig hash {Hash} was already broadcast; skipping updateConfig fan-out", currentHash);
                return 0;
            }

            var userIds = await LoadActiveNonBotUserIdsAsync(cancellationToken);
            if (userIds.Count == 0)
            {
                logger.LogInformation("AppConfig hash changed to {Hash}; no active user devices to notify", currentHash);
                return 0;
            }

            var updates = new TUpdates
            {
                Updates = new TVector<IUpdate>(new TUpdateConfig()),
                Users = [],
                Chats = [],
                Date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Seq = 0
            };

            var sent = 0;
            foreach (var userId in userIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await objectMessageSender.PushMessageToPeerAsync(userId.ToUserPeer(), updates);
                sent++;

                if (sent % BatchSize == 0)
                {
                    await Task.Delay(10, cancellationToken);
                }
            }

            var stateCollection = mongoDatabase.GetCollection<BsonDocument>(StateCollectionName);
            await stateCollection.UpdateOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", StateDocumentId),
                Builders<BsonDocument>.Update
                    .Set("NotifiedUsers", sent)
                    .Set("BroadcastCompletedAt", DateTime.UtcNow),
                cancellationToken: cancellationToken);

            logger.LogInformation(
                "Broadcasted updateConfig for AppConfig hash {Hash} to {Count} active users",
                currentHash,
                sent);
            return sent;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to broadcast updateConfig for AppConfig hash {Hash}", currentHash);
            return 0;
        }
    }

    private async Task<bool> TryClaimHashForBroadcastAsync(int hash, CancellationToken cancellationToken)
    {
        var stateCollection = mongoDatabase.GetCollection<BsonDocument>(StateCollectionName);
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("_id", StateDocumentId),
            Builders<BsonDocument>.Filter.Ne("LastBroadcastHash", hash));
        var update = Builders<BsonDocument>.Update
            .Set("LastBroadcastHash", hash)
            .Set("UpdatedAt", DateTime.UtcNow);

        var result = await stateCollection.UpdateOneAsync(filter, update, cancellationToken: cancellationToken);
        if (result.ModifiedCount > 0)
        {
            return true;
        }

        try
        {
            await stateCollection.InsertOneAsync(new BsonDocument
            {
                ["_id"] = StateDocumentId,
                ["LastBroadcastHash"] = hash,
                ["UpdatedAt"] = DateTime.UtcNow,
                ["NotifiedUsers"] = 0
            }, cancellationToken: cancellationToken);
            return true;
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            // Document already exists with LastBroadcastHash == hash (or another instance just claimed it).
            return false;
        }
    }

    private async Task<List<long>> LoadActiveNonBotUserIdsAsync(CancellationToken cancellationToken)
    {
        var devices = mongoDatabase.GetCollection<BsonDocument>(DeviceCollectionName);
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("IsActive", true),
            Builders<BsonDocument>.Filter.Gt("UserId", 0L));

        var rawIds = await devices.DistinctAsync<BsonValue>("UserId", filter, cancellationToken: cancellationToken);
        var values = await rawIds.ToListAsync(cancellationToken);

        var result = new HashSet<long>();
        foreach (var value in values)
        {
            var userId = value.BsonType switch
            {
                BsonType.Int64 => value.AsInt64,
                BsonType.Int32 => value.AsInt32,
                BsonType.Double => (long)value.AsDouble,
                _ => 0L
            };

            if (userId <= 0)
            {
                continue;
            }

            if (userId is >= MyTelegramConsts.BotUserInitId and <= MyTelegramConsts.ChatIdInitId)
            {
                continue;
            }

            result.Add(userId);
        }

        return [.. result];
    }

    private bool IsBroadcastEnabled()
    {
        var raw = configuration[$"{AppConfigHelper.SectionName}:{AppConfigHelper.BroadcastOnChangeKey}"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        return !bool.TryParse(raw, out var enabled) || enabled;
    }

    private int GetBroadcastDelaySeconds()
    {
        var raw = configuration[$"{AppConfigHelper.SectionName}:{AppConfigHelper.BroadcastDelaySecondsKey}"];
        if (int.TryParse(raw, out var seconds))
        {
            return Math.Clamp(seconds, 0, 300);
        }

        return 2;
    }
}
