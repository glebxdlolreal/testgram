using Microsoft.Extensions.Hosting;

namespace MyTelegram.Messenger.CommandServer.BackgroundServices;

public class ChannelViewsBackgroundService(IChannelMessageViewsAppService channelMessageViewsAppService,
    ILogger<ChannelViewsBackgroundService> logger) : BackgroundService
{
    // Rotation is checked and filters are saved periodically so a crash loses at most a few minutes of data.
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        channelMessageViewsAppService.LoadViewsFilters();

        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                channelMessageViewsAppService.RotateDaily();
                channelMessageViewsAppService.SaveViewsFilters();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);

        logger.LogInformation("Saving channel message views filter data.");
        channelMessageViewsAppService.SaveViewsFilters();
        logger.LogInformation("Channel message views filter data saved successfully.");
    }
}
