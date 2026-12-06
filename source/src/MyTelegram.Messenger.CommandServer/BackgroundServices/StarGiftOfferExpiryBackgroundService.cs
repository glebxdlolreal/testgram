using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.CommandServer.BackgroundServices;

/// <summary>
/// Declines purchase offers for collectible gifts whose duration ran out and refunds the buyer.
/// See https://corefork.telegram.org/api/gifts#collectible-gift-purchase-offers
/// </summary>
public class StarGiftOfferExpiryBackgroundService(
    IServiceScopeFactory serviceScopeFactory,
    ILogger<StarGiftOfferExpiryBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = serviceScopeFactory.CreateScope();
                var expired = await scope.ServiceProvider.GetRequiredService<IStarGiftOfferService>().ExpireDueAsync();
                if (expired > 0) logger.LogInformation("Expired {Count} star gift offers", expired);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Star gift offer expiry worker error");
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
