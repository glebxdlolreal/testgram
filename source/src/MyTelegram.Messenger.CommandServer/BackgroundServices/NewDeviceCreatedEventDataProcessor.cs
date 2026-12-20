using EventFlow.Aggregates.ExecutionResults;
using MyTelegram.Domain.Aggregates.Device;
using MyTelegram.Messenger.Services.ApiApps;
using MyTelegram.Messenger.Services.Auth;

namespace MyTelegram.Messenger.CommandServer.BackgroundServices;

public class NewDeviceCreatedEventDataProcessor(
    IQueuedCommandExecutor<DeviceAggregate, DeviceId, IExecutionResult> queuedCommandExecutor,
    IApiAppService apiAppService,
    IAuthKeyBindingGuard bindingGuard)
    : IDataProcessor<NewDeviceCreatedEvent>, ITransientDependency
{
    public async Task ProcessAsync(NewDeviceCreatedEvent eventData, CancellationToken cancellationToken = default)
    {
        // Session-server may replay device metadata after logout or on a new PFS connection.
        // A metadata refresh must not reactivate the old device or erase its bound user.
        try
        {
            if (eventData.UserId == 0)
                await bindingGuard.EnsureCanBindAsync(eventData.PermAuthKeyId, 0, cancellationToken);
            else
                await bindingGuard.EnsureActiveAsync(eventData.PermAuthKeyId, eventData.UserId, cancellationToken);
        }
        catch (RpcException error) when (error.RpcError.Message is
            "AUTH_KEY_UNREGISTERED" or "SESSION_PASSWORD_NEEDED" or "RPC_CALL_FAIL")
        {
            return;
        }

        var registeredApp = await apiAppService.GetByApiIdAsync(eventData.ApiId, cancellationToken);
        var resolvedAppName = registeredApp is { Title.Length: > 0 }
            ? registeredApp.Title
            : !string.IsNullOrWhiteSpace(eventData.AppName) &&
              !string.Equals(eventData.AppName, eventData.AppVersion, StringComparison.Ordinal)
                ? eventData.AppName
                : "Unknown";
        var isOfficialApp = registeredApp?.IsOfficial ?? false;
        var resolvedPlatform = !string.IsNullOrWhiteSpace(eventData.Platform)
            ? eventData.Platform
            : registeredApp?.Platform ?? string.Empty;

        var createDeviceCommand = new CreateDeviceCommand(DeviceId.Create(eventData.PermAuthKeyId),
            eventData.PermAuthKeyId,
            eventData.TempAuthKeyId,
            eventData.UserId,
            eventData.ApiId,
            resolvedAppName,
            eventData.AppVersion,
            isOfficialApp,
            eventData.PasswordPending,
            eventData.DeviceModel,
            resolvedPlatform,
            eventData.SystemVersion,
            eventData.SystemLangCode,
            eventData.LangPack,
            eventData.LangCode,
            eventData.Ip,
            eventData.Layer,
            eventData.Parameters
        );
        queuedCommandExecutor.Enqueue(createDeviceCommand);
    }
}