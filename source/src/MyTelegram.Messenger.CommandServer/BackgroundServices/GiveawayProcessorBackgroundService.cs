using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Giveaways;

namespace MyTelegram.Messenger.CommandServer.BackgroundServices;

/// <summary>
/// Background scheduler that monitors active giveaways and triggers <see cref="IGiveawayCompletionProcessor"/>
/// at each giveaway's <c>UntilDate</c>. Handles both <c>ObjectId</c> (prepaid via @PremiumBot) and
/// string-keyed giveaway rows safely.
/// </summary>
public class GiveawayProcessorBackgroundService(
    IMongoDatabase mongoDatabase,
    IServiceScopeFactory serviceScopeFactory,
    ILogger<GiveawayProcessorBackgroundService> logger) : BackgroundService
{
    private readonly Dictionary<string, (Timer Timer, int UntilDate)> _giveawayTimers = new();
    private readonly object _timersLock = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Giveaway processor service started");

        await ScheduleActiveGiveawaysAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
                await ScheduleActiveGiveawaysAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in giveaway processor loop");
            }
        }

        lock (_timersLock)
        {
            foreach (var entry in _giveawayTimers.Values)
            {
                entry.Timer.Dispose();
            }
            _giveawayTimers.Clear();
        }

        logger.LogInformation("Giveaway processor service stopped");
    }

    private async Task ScheduleActiveGiveawaysAsync(CancellationToken cancellationToken)
    {
        var currentTime = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var giveawayCol = mongoDatabase.GetCollection<BsonDocument>(GiveawayDocumentReader.GiveawaysCollectionName);
        var fb = Builders<BsonDocument>.Filter;

        var filter = fb.Or(
            fb.Eq("Status", "active"),
            fb.And(fb.Eq("Status", "completing"), fb.Lte("ClaimedUntil", currentTime)));
        var activeGiveaways = await giveawayCol.Find(filter).ToListAsync(cancellationToken);

        foreach (var doc in activeGiveaways)
        {
            var parsed = GiveawayDocumentReader.Parse(doc);
            var giveawayKey = parsed.GiveawayKey;
            var rawId = parsed.RawId;

            var untilDate = parsed.UntilDate;
            if (untilDate <= 0 && doc.Contains("CompleteAt"))
            {
                untilDate = GiveawayDocumentReader.GetTimestamp(doc, "CompleteAt");
            }

            if (untilDate <= 0)
            {
                logger.LogWarning("Giveaway {GiveawayKey} has no valid UntilDate or CompleteAt field", giveawayKey);
                continue;
            }

            lock (_timersLock)
            {
                if (_giveawayTimers.TryGetValue(giveawayKey, out var existing))
                {
                    if (existing.UntilDate == untilDate)
                    {
                        continue;
                    }

                    existing.Timer.Dispose();
                    _giveawayTimers.Remove(giveawayKey);
                }
            }

            var delay = TimeSpan.FromSeconds(untilDate - currentTime);
            if (delay.TotalSeconds <= 0)
            {
                logger.LogInformation("Giveaway {GiveawayKey} already expired, completing now", giveawayKey);
                _ = Task.Run(() => CompleteGiveawaySafelyAsync(rawId, giveawayKey), cancellationToken);
            }
            else if (delay.TotalMilliseconds > uint.MaxValue)
            {
                logger.LogInformation("Giveaway {GiveawayKey} is >49 days away ({Days:F1} days), will reschedule later",
                    giveawayKey, delay.TotalDays);
            }
            else
            {
                logger.LogInformation("Scheduling giveaway {GiveawayKey} to complete in {Seconds:F0}s (at {UntilDate})",
                    giveawayKey, delay.TotalSeconds, DateTimeOffset.FromUnixTimeSeconds(untilDate));

                var timer = new Timer(
                    _ => _ = Task.Run(() => CompleteGiveawaySafelyAsync(rawId, giveawayKey)),
                    null,
                    delay,
                    Timeout.InfiniteTimeSpan);

                lock (_timersLock)
                {
                    _giveawayTimers[giveawayKey] = (timer, untilDate);
                }
            }
        }
    }

    private async Task CompleteGiveawaySafelyAsync(BsonValue rawId, string giveawayKey)
    {
        try
        {
            lock (_timersLock)
            {
                if (_giveawayTimers.Remove(giveawayKey, out var entry))
                {
                    entry.Timer.Dispose();
                }
            }

            using var scope = serviceScopeFactory.CreateScope();
            var processor = scope.ServiceProvider.GetRequiredService<IGiveawayCompletionProcessor>();
            await processor.CompleteGiveawayByIdAsync(rawId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error completing giveaway {GiveawayKey}", giveawayKey);
        }
    }
}
