using EventFlow.Aggregates.ExecutionResults;
using MyTelegram.Domain.Aggregates.Device;
using MyTelegram.Messenger.Services.ApiApps;

namespace MyTelegram.Messenger.CommandServer.BackgroundServices;

public class NewDeviceCreatedEventDataProcessor(
    IQueuedCommandExecutor<DeviceAggregate, DeviceId, IExecutionResult> queuedCommandExecutor,
    IApiAppService apiAppService)
    : IDataProcessor<NewDeviceCreatedEvent>, ITransientDependency
{
    public async Task ProcessAsync(NewDeviceCreatedEvent eventData, CancellationToken cancellationToken = default)
    {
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