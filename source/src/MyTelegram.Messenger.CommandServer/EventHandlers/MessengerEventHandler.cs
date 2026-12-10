using System.Collections.Concurrent;
using MyTelegram.Domain.Aggregates.Device;
using MyTelegram.Messenger.Services.Phone;
using StackExchange.Redis;

namespace MyTelegram.Messenger.CommandServer.EventHandlers;

public class MessengerEventHandler(
    ICommandBus commandBus,
    IMessageQueueProcessor<MessengerCommandDataReceivedEvent> processor,
    IObjectMessageSender objectMessageSender,
    IMessageQueueProcessor<NewDeviceCreatedEvent> newDeviceCreatedProcessor,
    IUserAccessHashKeyCache userAccessHashKeyCache,
    IConnectionMultiplexer? redis = null,
    ILogger<MessengerEventHandler>? logger = null)
    :
        IEventHandler<MessengerCommandDataReceivedEvent>,
        IEventHandler<NewDeviceCreatedEvent>,
        IEventHandler<BindUserIdToAuthKeyIntegrationEvent>,
        IEventHandler<AuthKeyUnRegisteredIntegrationEvent>,
        IEventHandler<UserIsOnlineEvent>, ITransientDependency
{
    private const int PushOnlineTtlSeconds = 90;
    private const long PushOnlineRefreshIntervalMs = 30_000;
    private const string PushOnlineKeyPrefix = "push:online:";
    private static readonly ConcurrentDictionary<long, long> LastOnlineMarkTicks = new();

    public Task HandleEventAsync(AuthKeyUnRegisteredIntegrationEvent eventData)
    {
        var command = new UnRegisterDeviceForAuthKeyCommand(DeviceId.Create(eventData.PermAuthKeyId),
            eventData.PermAuthKeyId,
            eventData.TempAuthKeyId);
        return commandBus.PublishAsync(command);
    }

    public Task HandleEventAsync(BindUserIdToAuthKeyIntegrationEvent eventData)
    {
        var command = new BindUserIdToDeviceCommand(DeviceId.Create(eventData.PermAuthKeyId),
            eventData.UserId,
            eventData.PermAuthKeyId);
        return commandBus.PublishAsync(command);
    }

    public Task HandleEventAsync(MessengerCommandDataReceivedEvent eventData)
    {
        // Enqueue synchronously first so per-session FIFO ordering matches broker delivery order
        // without blocking on Redis round-trips.
        processor.Enqueue(eventData, eventData.PermAuthKeyId);

        _ = RememberAccessHashKeySafeAsync(eventData.UserId, eventData.AccessHashKeyId);
        if (eventData.PermAuthKeyId != 0 && eventData.UserId != 0)
        {
            RefreshPushOnlineThrottled(eventData.PermAuthKeyId);
        }

        return Task.CompletedTask;
    }

    public Task HandleEventAsync(NewDeviceCreatedEvent eventData)
    {
        newDeviceCreatedProcessor.Enqueue(eventData, eventData.PermAuthKeyId);
        return Task.CompletedTask;
    }

    public async Task HandleEventAsync(UserIsOnlineEvent eventData)
    {
        if (eventData.PermAuthKeyId != 0 && eventData.UserId != 0)
        {
            RefreshPushOnlineThrottled(eventData.PermAuthKeyId, force: true);
        }

        var updatesTooLong = new TUpdatesTooLong();
        await objectMessageSender.PushSessionMessageToAuthKeyIdAsync(eventData.TempAuthKeyId, updatesTooLong);
    }

    private async Task RememberAccessHashKeySafeAsync(long userId, long accessHashKeyId)
    {
        try
        {
            await userAccessHashKeyCache.RememberAsync(userId, accessHashKeyId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Failed to cache accessHashKeyId for userId={UserId}", userId);
        }
    }

    private void RefreshPushOnlineThrottled(long permAuthKeyId, bool force = false)
    {
        if (redis == null)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (!force &&
            LastOnlineMarkTicks.TryGetValue(permAuthKeyId, out var prev) &&
            now - prev < PushOnlineRefreshIntervalMs)
        {
            return;
        }

        LastOnlineMarkTicks[permAuthKeyId] = now;
        if (LastOnlineMarkTicks.Count > 50_000)
        {
            LastOnlineMarkTicks.Clear();
        }

        try
        {
            _ = redis.GetDatabase().StringSetAsync(
                PushOnlineKeyPrefix + permAuthKeyId.ToString("x"),
                "1",
                TimeSpan.FromSeconds(PushOnlineTtlSeconds),
                flags: CommandFlags.FireAndForget);
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Failed to refresh push online marker from CommandServer for permAuthKeyId={PermAuthKeyId}",
                permAuthKeyId);
        }
    }
}
