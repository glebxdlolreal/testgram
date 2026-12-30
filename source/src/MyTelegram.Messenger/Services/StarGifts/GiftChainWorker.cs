using Microsoft.Extensions.Hosting;

namespace MyTelegram.Messenger.Services.StarGifts;

public sealed class GiftChainWorker(IGiftIssuer issuer, GiftChainService service, ILogger<GiftChainWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!issuer.Enabled) return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (await service.ProcessNext()) continue;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "NFT settlement failed; the reserved operation will be retried");
            }
            await Task.Delay(TimeSpan.FromSeconds(4), ct);
        }
    }
}
