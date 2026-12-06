using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;

namespace MyTelegram.Messenger.CommandServer.BackgroundServices;

/// <summary>
/// Periodically runs <see cref="SuggestedPostSettlementProcessor"/> to settle published paid
/// suggested posts whose <c>SettleAt</c> (<c>PublishedAt + stars_suggested_post_age_min</c>) has elapsed.
/// See https://corefork.telegram.org/api/suggested-posts
/// </summary>
public class SuggestedPostSettlementBackgroundService(
    IServiceScopeFactory serviceScopeFactory,
    ILogger<SuggestedPostSettlementBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Suggested post settlement worker started");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = serviceScopeFactory.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<SuggestedPostSettlementProcessor>();
                await processor.ProcessOnceAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Suggested post settlement worker error");
            }

            try
            {
                await Task.Delay(PollInterval, stoppingToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }
}
