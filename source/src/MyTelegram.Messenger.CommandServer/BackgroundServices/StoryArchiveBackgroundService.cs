using Microsoft.Extensions.Hosting;
using MyTelegram.Messenger.Services.Stories;

namespace MyTelegram.Messenger.CommandServer.BackgroundServices;

/// <summary>
/// Background service that automatically archives newly expired stories and emits expiration
/// <c>updateStory</c> pushes to eligible viewers. Runs every 5 minutes.
/// </summary>
public class StoryArchiveBackgroundService(
    IStoryArchiveProcessor storyArchiveProcessor,
    ILogger<StoryArchiveBackgroundService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Story archive service started");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await storyArchiveProcessor.ArchiveExpiredStoriesAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error archiving expired stories");
            }

            // Run every 5 minutes
            await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
        }

        logger.LogInformation("Story archive service stopped");
    }
}
