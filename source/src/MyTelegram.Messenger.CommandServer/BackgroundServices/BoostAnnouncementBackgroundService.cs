using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MyTelegram.Messenger.Services.Boosts;

namespace MyTelegram.Messenger.CommandServer.BackgroundServices;

/// <summary>
/// Flushes grouped <c>messageActionBoostApply</c> service messages after the boost grouping window
/// (up to 15 seconds per https://corefork.telegram.org/api/boost).
/// </summary>
public sealed class BoostAnnouncementBackgroundService(
    IServiceScopeFactory serviceScopeFactory,
    ILogger<BoostAnnouncementBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Boost announcement worker started");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = serviceScopeFactory.CreateScope();
                var announcementService = scope.ServiceProvider.GetRequiredService<IBoostAnnouncementService>();
                await announcementService.FlushDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Boost announcement worker error");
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
