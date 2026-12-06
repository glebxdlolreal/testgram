using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.QueryServer.BackgroundServices;

/// <summary>
/// Drives gift auctions: starts them, closes due rounds, delivers won gifts and refunds bids.
/// See https://corefork.telegram.org/api/auctions
/// </summary>
public class AuctionRoundBackgroundService(
    IServiceScopeFactory serviceScopeFactory,
    ILogger<AuctionRoundBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = serviceScopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IStarGiftAuctionService>().ProcessDueRoundsAsync();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "AuctionRound error");
            }

            try
            {
                await Task.Delay(5_000, stoppingToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }
}
