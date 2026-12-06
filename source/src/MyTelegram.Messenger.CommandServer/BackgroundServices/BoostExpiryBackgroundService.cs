using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MyTelegram.Messenger.Services.Boosts;

namespace MyTelegram.Messenger.CommandServer.BackgroundServices;

/// <summary>
/// Periodically reconciles expired channel boosts so <c>channel.level</c> drops when boosts expire
/// and channel bot admins receive <c>updateBotChatBoost</c> removal notifications.
/// </summary>
public sealed class BoostExpiryBackgroundService(
    IServiceScopeFactory serviceScopeFactory,
    ILogger<BoostExpiryBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Boost expiry worker started");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = serviceScopeFactory.CreateScope();
                var boostService = scope.ServiceProvider.GetRequiredService<IBoostService>();
                var expired = await boostService.ProcessExpiredChannelBoostsAsync(stoppingToken);
                if (expired > 0)
                {
                    logger.LogInformation("Processed {Count} expired channel boosts", expired);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Boost expiry worker error");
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
