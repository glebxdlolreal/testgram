using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MyTelegram.Messenger.QueryServer.EventHandlers;

namespace MyTelegram.Messenger.QueryServer.BackgroundServices;

public interface IPushNotificationBackgroundQueue
{
    bool TryEnqueue(LayeredPushMessageCreatedIntegrationEvent eventData);
}

/// <summary>
/// Bounded background worker pool that executes external FCM/APNS/WebPush HTTP deliveries
/// off the RabbitMQ consumer shards so slow push gateways never delay MTProto live updates.
/// </summary>
public sealed class PushNotificationBackgroundService(
    IServiceProvider serviceProvider,
    ILogger<PushNotificationBackgroundService> logger)
    : BackgroundService, IPushNotificationBackgroundQueue
{
    private const int MaxQueuedItems = 4096;
    private const int WorkerCount = 4;

    private readonly Channel<LayeredPushMessageCreatedIntegrationEvent> _channel =
        Channel.CreateBounded<LayeredPushMessageCreatedIntegrationEvent>(new BoundedChannelOptions(MaxQueuedItems)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = false,
            SingleWriter = false
        });

    private long _droppedCount;

    public bool TryEnqueue(LayeredPushMessageCreatedIntegrationEvent eventData)
    {
        if (_channel.Writer.TryWrite(eventData))
        {
            return true;
        }

        var dropped = Interlocked.Increment(ref _droppedCount);
        if (dropped % 100 == 1)
        {
            logger.LogWarning("Push notification background queue rejected event (total dropped: {Dropped})", dropped);
        }

        return false;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workers = new Task[WorkerCount];
        for (var i = 0; i < WorkerCount; i++)
        {
            workers[i] = RunWorkerAsync(stoppingToken);
        }

        return Task.WhenAll(workers);
    }

    private async Task RunWorkerAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var item in _channel.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    using var scope = serviceProvider.CreateScope();
                    var handler = scope.ServiceProvider.GetRequiredService<PushNotificationEventHandler>();
                    await handler.DeliverAsync(item).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Background push delivery worker failed for peer {PeerId}", item.PeerId);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
