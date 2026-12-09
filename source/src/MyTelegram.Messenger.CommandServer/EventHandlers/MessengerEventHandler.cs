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
    private const string PushOnlineKeyPrefix = "push:online:";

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

    public async Task HandleEventAsync(MessengerCommandDataReceivedEvent eventData)
    {
        await userAccessHashKeyCache.RememberAsync(eventData.UserId, eventData.AccessHashKeyId);
        if (eventData.PermAuthKeyId != 0 && eventData.UserId != 0)
        {
            await MarkPushOnlineSafeAsync(eventData.PermAuthKeyId);
        }

        processor.Enqueue(eventData, eventData.PermAuthKeyId);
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
            await MarkPushOnlineSafeAsync(eventData.PermAuthKeyId);
        }

        var updatesTooLong = new TUpdatesTooLong();
        await objectMessageSender.PushSessionMessageToAuthKeyIdAsync(eventData.TempAuthKeyId, updatesTooLong);
    }

    private async Task MarkPushOnlineSafeAsync(long permAuthKeyId)
    {
        if (redis == null)
        {
            return;
        }

        try
        {
            await redis.GetDatabase().StringSetAsync(
                PushOnlineKeyPrefix + permAuthKeyId.ToString("x"),
                "1",
                TimeSpan.FromSeconds(PushOnlineTtlSeconds));
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Failed to refresh push online marker from CommandServer for permAuthKeyId={PermAuthKeyId}",
                permAuthKeyId);
        }
    }
}
