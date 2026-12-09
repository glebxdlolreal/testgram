using Microsoft.Extensions.Hosting;
using MyTelegram.Messenger.Services.Phone;

namespace MyTelegram.Messenger.CommandServer.BackgroundServices;

/// <summary>
/// Periodically drives <see cref="ScheduledGroupCallService"/> to auto-start scheduled group calls
/// when their <c>schedule_date</c> arrives and notify subscribed users.
/// </summary>
public sealed class ScheduledGroupCallBackgroundService(
    ScheduledGroupCallService scheduledGroupCallService,
    ILogger<ScheduledGroupCallBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Scheduled group call worker started");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var started = await scheduledGroupCallService.ProcessDueAsync(stoppingToken);
                if (started > 0)
                {
                    logger.LogInformation("Auto-started {Count} scheduled group call(s)", started);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Scheduled group call worker error");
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
