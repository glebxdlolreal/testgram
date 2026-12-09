using MyTelegram.Messenger.QueryServer.Services;
using MyTelegram.Services.ApiApps;

namespace MyTelegram.Messenger.QueryServer.EventHandlers;

/// <summary>
/// Drops cached <c>api_apps</c> entries (and per-app push credentials) in query-server whenever
/// the developer portal creates, updates, or revokes an API application.
/// </summary>
public sealed class ApiAppCacheInvalidatedEventHandler(
    IApiAppLookup apiAppLookup,
    IAppPushCredentialsProvider? appPushCredentialsProvider = null)
    : IEventHandler<ApiAppCacheInvalidatedEvent>, ITransientDependency
{
    public Task HandleEventAsync(ApiAppCacheInvalidatedEvent eventData)
    {
        apiAppLookup.Invalidate(eventData.ApiId);
        appPushCredentialsProvider?.Invalidate(eventData.ApiId);
        return Task.CompletedTask;
    }
}
