using MyTelegram.ApiApps;

namespace MyTelegram.Services.ApiApps;

/// <summary>
/// Read-only cached lookup of registered API applications (<c>api_apps</c>), shared across
/// <c>MyTelegram.Converters</c> and <c>MyTelegram.Messenger</c>.
/// </summary>
public interface IApiAppLookup
{
    bool TryGetCached(int apiId, out ApiAppSummary? app);

    Task<ApiAppSummary?> GetByApiIdAsync(int apiId, CancellationToken cancellationToken = default);

    void Invalidate(int apiId);

    Task WarmUpAsync(CancellationToken cancellationToken = default);
}
