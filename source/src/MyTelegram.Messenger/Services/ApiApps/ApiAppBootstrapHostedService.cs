using Microsoft.Extensions.Hosting;

namespace MyTelegram.Messenger.Services.ApiApps;

/// <summary>
/// Ensures <c>api_apps</c> indexes and built-in official client apps exist and warms the in-memory
/// cache when command-server or query-server starts.
/// </summary>
public sealed class ApiAppBootstrapHostedService(
    IApiAppService apiAppService,
    ILogger<ApiAppBootstrapHostedService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await apiAppService.EnsureInitializedAndSeededAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to initialize and warm up api_apps cache on startup");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
