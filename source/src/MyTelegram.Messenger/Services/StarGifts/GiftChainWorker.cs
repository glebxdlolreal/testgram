using Microsoft.Extensions.Hosting;

namespace MyTelegram.Messenger.Services.StarGifts;

public sealed class GiftChainWorker(IGiftIssuer issuer, GiftChainService service, ILogger<GiftChainWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!issuer.EnabledFor(false) && !issuer.EnabledFor(true)) return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var didWork = false;
                if (issuer.EnabledFor(false)) didWork |= await service.ProcessNext();
                if (issuer.EnabledFor(true)) didWork |= await service.ProcessNext(true);
                if (didWork) continue;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "NFT settlement failed; the reserved operation will be retried");
            }
            await Task.Delay(TimeSpan.FromSeconds(4), ct);
        }
    }
}
