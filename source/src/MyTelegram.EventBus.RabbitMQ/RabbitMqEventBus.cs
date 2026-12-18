using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using CommunityToolkit.HighPerformance.Buffers;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Polly.Retry;

namespace MyTelegram.EventBus.RabbitMQ;

public sealed class RabbitMqEventBus(
    ILogger<RabbitMqEventBus> logger,
    IServiceProvider serviceProvider,
    IOptions<EventBusRabbitMqOptions> options,
    IOptionsMonitor<RabbitMqOptions> rabbitmqOptions,
    IRabbitMqSerializer rabbitMqSerializer,
    IOptions<EventBusSubscriptionInfo> subscriptionOptions,
    IRabbitMqPartitionKeyResolver? partitionKeyResolver = null) : IEventBus,
    IDisposable, IHostedService
{
    public const string PartitionKeyHeaderName = "x-partition-key";
    private const string ExchangeName = "mytelegram_exchange";
    private const int MaxPooledPublishChannels = 32;
    private static readonly CreateChannelOptions ConfirmPublishChannelOptions = new(
        publisherConfirmationsEnabled: true,
        publisherConfirmationTrackingEnabled: true);
    private static readonly CreateChannelOptions FastPublishChannelOptions = new(
        publisherConfirmationsEnabled: false,
        publisherConfirmationTrackingEnabled: false);
    private static readonly BasicProperties PersistentProperties = new()
    {
        DeliveryMode = DeliveryModes.Persistent
    };
    private static readonly BasicProperties TransientProperties = new()
    {
        DeliveryMode = DeliveryModes.Transient
    };
    internal static readonly FrozenSet<string> TransientRoutingKeys = FrozenSet.ToFrozenSet(
    [
        "EncryptedMessage",
        "EncryptedMessageResponse",
        "UnencryptedMessage",
        "UnencryptedMessageResponse",
        "FileDataResultResponseReceivedEvent",
        "DataResultResponseReceivedEvent",
        "DataResultResponseWithUserIdReceivedEvent",
        "QuickAckEvent",
        "PingTimeoutEvent",
        "TransportErrorEvent",
        "AuthKeyNotFoundEvent",
        "DownloadDataReceivedEvent",
        "UploadDataReceivedEvent",
        // Hot-path real-time MTProto RPC, domain-event fanout, and update push routing keys:
        // EventFlow domain events and UpdatesReadModel are already durably written to MongoDB;
        // skipping RabbitMQ disk fsync + confirm RTT eliminates tens of ms per hop.
        "DomainEventMessage",
        "LayeredPushMessageCreatedIntegrationEvent",
        "LayeredAuthKeyIdMessageCreatedIntegrationEvent",
        "PushMessageToPeerEvent",
        "MessengerCommandDataReceivedEvent",
        "MessengerQueryDataReceivedEvent",
        "StickerDataReceivedEvent",
        "ClientDisconnectedEvent",
        "UserIsOnlineEvent",
        "BindUserIdToSessionEvent",
        "NewDeviceCreatedEvent"
    ], StringComparer.Ordinal);

    private readonly ConcurrentBag<IChannel> _confirmPublishChannels = new();
    private readonly SemaphoreSlim _confirmChannelPoolLimiter = new(MaxPooledPublishChannels, MaxPooledPublishChannels);
    private readonly ConcurrentBag<IChannel> _fastPublishChannels = new();
    private readonly SemaphoreSlim _fastChannelPoolLimiter = new(MaxPooledPublishChannels, MaxPooledPublishChannels);
    private readonly SemaphoreSlim _consumerAckLock = new(1, 1);

    private readonly ResiliencePipeline _pipeline = CreateResiliencePipeline(Math.Max(options.Value.RetryCount, 3));
    private readonly string _queueName = options.Value.ClientName;
    private readonly EventBusSubscriptionInfo _subscriptionInfo = subscriptionOptions.Value;
    private IConnection? _rabbitMQConnection;
    private IChannel? _consumerChannel;
    private string? _consumerTag;
    private Channel<DeliveryWorkItem>[] _shardChannels = [];
    private Task[] _workerTasks = [];
    private CancellationTokenSource? _startupCts;
    private long _channelGeneration;
    private long _roundRobinCounter;
    private int _recreatingConsumer;
    private Task? _connectTask;

    public Task PublishAsync<TEventData>(TEventData eventData, string? eventType = null)
        where TEventData : class
        => PublishAsync(eventData, partitionKey: null, eventType: eventType);

    public async Task PublishAsync<TEventData>(TEventData eventData, long? partitionKey, string? eventType = null)
        where TEventData : class
    {
        var routingKey = eventType ?? eventData.GetType().Name;

        using var writer = new ArrayPoolBufferWriter<byte>();
        rabbitMqSerializer.Serialize(writer, eventData);
        var body = writer.WrittenMemory;

        var isTransient = TransientRoutingKeys.Contains(routingKey);
        BasicProperties properties;
        if (partitionKey.HasValue)
        {
            properties = new BasicProperties
            {
                DeliveryMode = isTransient ? DeliveryModes.Transient : DeliveryModes.Persistent,
                Headers = new Dictionary<string, object?>
                {
                    [PartitionKeyHeaderName] = partitionKey.Value
                }
            };
        }
        else
        {
            properties = isTransient ? TransientProperties : PersistentProperties;
        }

        await _pipeline.ExecuteAsync(async ct =>
        {
            var channel = await RentPublishChannelAsync(isTransient, ct).ConfigureAwait(false);
            var channelUsable = false;
            try
            {
                if (logger.IsEnabled(LogLevel.Trace))
                {
                    logger.LogTrace("Publishing event to RabbitMQ: {EventName}", routingKey);
                }

                await channel.BasicPublishAsync(
                    exchange: ExchangeName,
                    routingKey: routingKey,
                    mandatory: false,
                    basicProperties: properties,
                    body: body,
                    cancellationToken: ct).ConfigureAwait(false);

                channelUsable = true;
            }
            finally
            {
                await ReturnPublishChannelAsync(channel, isTransient, channelUsable).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
    }

    private async Task<IChannel> RentPublishChannelAsync(bool isTransient, CancellationToken cancellationToken)
    {
        var limiter = isTransient ? _fastChannelPoolLimiter : _confirmChannelPoolLimiter;
        var pool = isTransient ? _fastPublishChannels : _confirmPublishChannels;
        var channelOptions = isTransient ? FastPublishChannelOptions : ConfirmPublishChannelOptions;

        await limiter.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (pool.TryTake(out var pooledChannel))
            {
                if (pooledChannel.IsOpen)
                {
                    return pooledChannel;
                }

                await pooledChannel.DisposeAsync().ConfigureAwait(false);
            }

            var connection = _rabbitMQConnection;
            if (connection == null || !connection.IsOpen)
            {
                throw new BrokerUnreachableException(new InvalidOperationException("RabbitMQ connection is not open"));
            }

            var channel = await connection.CreateChannelAsync(channelOptions, cancellationToken).ConfigureAwait(false);
            await channel.ExchangeDeclareAsync(
                exchange: ExchangeName,
                type: "direct",
                durable: rabbitmqOptions.CurrentValue.ExchangeDurable,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return channel;
        }
        catch
        {
            limiter.Release();
            throw;
        }
    }

    private async Task ReturnPublishChannelAsync(IChannel channel, bool isTransient, bool usable)
    {
        var limiter = isTransient ? _fastChannelPoolLimiter : _confirmChannelPoolLimiter;
        var pool = isTransient ? _fastPublishChannels : _confirmPublishChannels;
        try
        {
            // A channel is not thread safe; it is used by one publish at a time and returned afterwards.
            if (usable && channel.IsOpen)
            {
                pool.Add(channel);
                return;
            }

            await channel.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            limiter.Release();
        }
    }

    public void Dispose()
    {
        _startupCts?.Cancel();
        _startupCts?.Dispose();
        _consumerChannel?.Dispose();
        while (_confirmPublishChannels.TryTake(out var ch))
        {
            ch.Dispose();
        }
        while (_fastPublishChannels.TryTake(out var ch))
        {
            ch.Dispose();
        }
        _rabbitMQConnection?.Dispose();
        _confirmChannelPoolLimiter.Dispose();
        _fastChannelPoolLimiter.Dispose();
        _consumerAckLock.Dispose();
    }

    internal static int ComputeShardIndex(long? partitionKey, int shardCount, ref long roundRobinCounter)
    {
        if (shardCount <= 1)
        {
            return 0;
        }

        if (partitionKey.HasValue)
        {
            // Mix bits (SplitMix64 finalizer) so sequential or aligned keys distribute evenly across shards.
            var x = (ulong)partitionKey.Value;
            x = (x ^ (x >> 30)) * 0xbf58476d1ce4e5b9UL;
            x = (x ^ (x >> 27)) * 0x94d049bb133111ebUL;
            x ^= x >> 31;
            return (int)(x % (ulong)shardCount);
        }

        var next = (ulong)Interlocked.Increment(ref roundRobinCounter);
        return (int)(next % (ulong)shardCount);
    }

    internal static long? TryReadPartitionKeyHeader(IReadOnlyBasicProperties? properties)
    {
        if (properties?.Headers == null || !properties.Headers.TryGetValue(PartitionKeyHeaderName, out var raw) || raw == null)
        {
            return null;
        }

        return raw switch
        {
            long l => l,
            int i => i,
            ulong ul => unchecked((long)ul),
            uint ui => ui,
            short s => s,
            byte b => b,
            byte[] bytes when long.TryParse(Encoding.UTF8.GetString(bytes), out var parsed) => parsed,
            string str when long.TryParse(str, out var parsed) => parsed,
            _ => null
        };
    }

    private async Task OnMessageReceived(object sender, BasicDeliverEventArgs eventArgs)
    {
        var shards = _shardChannels;
        if (shards.Length == 0)
        {
            return;
        }

        // Copy delivery body into a pooled buffer before returning from callback so RabbitMQ client can safely reuse buffers.
        var bodySpan = eventArgs.Body.Span;
        var length = bodySpan.Length;
        var buffer = length > 0 ? ArrayPool<byte>.Shared.Rent(length) : [];
        if (length > 0)
        {
            bodySpan.CopyTo(buffer);
        }

        var bodyMemory = length > 0 ? buffer.AsMemory(0, length) : ReadOnlyMemory<byte>.Empty;
        long? partitionKey = TryReadPartitionKeyHeader(eventArgs.BasicProperties);
        if (!partitionKey.HasValue && partitionKeyResolver != null)
        {
            try
            {
                partitionKey = partitionKeyResolver.ResolvePartitionKey(eventArgs.RoutingKey, bodyMemory);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Partition key resolver failed for routingKey={RoutingKey}", eventArgs.RoutingKey);
            }
        }

        var shardIndex = ComputeShardIndex(partitionKey, shards.Length, ref _roundRobinCounter);
        var item = new DeliveryWorkItem(eventArgs.DeliveryTag, Volatile.Read(ref _channelGeneration), eventArgs.RoutingKey, buffer, length);
        try
        {
            await shards[shardIndex].Writer.WriteAsync(item).ConfigureAwait(false);
        }
        catch
        {
            if (length > 0)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            throw;
        }
    }

    private async Task RunDeliveryWorkerAsync(ChannelReader<DeliveryWorkItem> reader)
    {
        var maxRetries = Math.Max(rabbitmqOptions.CurrentValue.ConsumerMaxRetries, 1);
        await foreach (var item in reader.ReadAllAsync().ConfigureAwait(false))
        {
            var handled = false;
            try
            {
                var body = item.Length > 0 ? item.Buffer.AsMemory(0, item.Length) : ReadOnlyMemory<byte>.Empty;
                for (var attempt = 1; attempt <= maxRetries; attempt++)
                {
                    try
                    {
                        await ProcessEvent(item.RoutingKey, body).ConfigureAwait(false);
                        handled = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (attempt < maxRetries)
                        {
                            logger.LogWarning(
                                ex,
                                "Failed to process RabbitMQ message, retrying. EventName: {EventName}, Attempt: {Attempt}, MaxRetries: {MaxRetries}",
                                item.RoutingKey,
                                attempt,
                                maxRetries);
                            await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt)).ConfigureAwait(false);
                        }
                        else
                        {
                            logger.LogError(
                                ex,
                                "Failed to process RabbitMQ message after all retries, message is nacked. EventName: {EventName}, MaxRetries: {MaxRetries}, DeliveryTag: {DeliveryTag}",
                                item.RoutingKey,
                                maxRetries,
                                item.DeliveryTag);
                        }
                    }
                }
            }
            finally
            {
                if (item.Length > 0)
                {
                    ArrayPool<byte>.Shared.Return(item.Buffer);
                }
            }

            await AcknowledgeDeliveryAsync(item.DeliveryTag, item.ChannelGeneration, handled).ConfigureAwait(false);
        }
    }

    private async Task AcknowledgeDeliveryAsync(ulong deliveryTag, long channelGeneration, bool ack)
    {
        if (Volatile.Read(ref _channelGeneration) != channelGeneration)
        {
            return;
        }

        var channel = _consumerChannel;
        if (channel == null || !channel.IsOpen)
        {
            return;
        }

        await _consumerAckLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _channelGeneration) != channelGeneration || !channel.IsOpen)
            {
                return;
            }

            if (ack)
            {
                await channel.BasicAckAsync(deliveryTag, multiple: false).ConfigureAwait(false);
            }
            else
            {
                await channel.BasicNackAsync(deliveryTag, multiple: false, requeue: false).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "RabbitMQ delivery {Action} failed for deliveryTag {DeliveryTag}", ack ? "ACK" : "NACK", deliveryTag);
        }
        finally
        {
            _consumerAckLock.Release();
        }
    }

    private async Task ProcessEvent(string eventName, ReadOnlyMemory<byte> body)
    {
        if (logger.IsEnabled(LogLevel.Trace))
        {
            logger.LogTrace("Processing RabbitMQ event: {EventName}", eventName);
        }

        if (!_subscriptionInfo.EventTypes.TryGetValue(eventName, out var eventType))
        {
            logger.LogWarning("Unable to resolve event type for event name {EventName} (subscribed count: {SubscribedCount})",
                eventName, _subscriptionInfo.EventTypes.Count);
            return;
        }

        var eventData = rabbitMqSerializer.Deserialize(eventType, body);
        if (_subscriptionInfo.TryGetHandlers(eventType, out var handlers))
        {
            foreach (var handler in handlers ?? [])
            {
                await handler(eventData, serviceProvider).ConfigureAwait(false);
            }
        }
    }

    private static Task<IConnection> CreateConnectionAsync(RabbitMqOptions opts, CancellationToken ct) =>
        new ConnectionFactory
        {
            HostName = opts.HostName,
            Port = opts.Port,
            UserName = opts.UserName,
            Password = opts.Password,
            AutomaticRecoveryEnabled = true
        }.CreateConnectionAsync(ct);

    /// <summary>For a single offline maintenance process. Never subscribe to the live worker queue.</summary>
    public async Task ConnectPublisherOnlyAsync(CancellationToken ct)
    {
        if (_connectTask != null || _rabbitMQConnection != null)
            throw new InvalidOperationException("Bus is already started");
        _rabbitMQConnection = await CreateConnectionAsync(rabbitmqOptions.CurrentValue, ct).ConfigureAwait(false);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _startupCts = new CancellationTokenSource();
        _connectTask = Task.Run(() => ConnectAndStartConsumingAsync(_startupCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task ConnectAndStartConsumingAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                logger.LogInformation("Starting RabbitMQ connection on a background thread");
                var opts = rabbitmqOptions.CurrentValue;
                _rabbitMQConnection = await CreateConnectionAsync(opts, ct).ConfigureAwait(false);
                if (!_rabbitMQConnection.IsOpen)
                {
                    await Task.Delay(2000, ct).ConfigureAwait(false);
                    continue;
                }

                _rabbitMQConnection.ConnectionShutdownAsync += (_, ea) =>
                {
                    // Bump generation immediately on connection drop (strictly BEFORE AutomaticRecovery
                    // can deliver tag 1 on the recovered channel; bumping in RecoverySucceededAsync
                    // raced with already-delivered post-recovery tags and caused them to skip ACK!).
                    Interlocked.Increment(ref _channelGeneration);
                    logger.LogWarning("RabbitMQ connection shut down: {ReplyText}", ea.ReplyText);
                    return Task.CompletedTask;
                };

                _consumerChannel = await _rabbitMQConnection.CreateChannelAsync(cancellationToken: ct).ConfigureAwait(false);
                Interlocked.Increment(ref _channelGeneration);
                AttachConsumerChannelHandlers(_consumerChannel, ct);

                await _consumerChannel.ExchangeDeclareAsync(
                    exchange: ExchangeName,
                    type: "direct",
                    durable: opts.ExchangeDurable,
                    cancellationToken: ct).ConfigureAwait(false);

                Dictionary<string, object?>? queueArgs = null;
                if (opts.EnableDeadLetterExchange)
                {
                    var dlxExchange = $"{ExchangeName}_dlx";
                    var dlxQueue = $"{_queueName}.dlq";
                    await _consumerChannel.ExchangeDeclareAsync(
                        exchange: dlxExchange,
                        type: "direct",
                        durable: true,
                        cancellationToken: ct).ConfigureAwait(false);
                    await _consumerChannel.QueueDeclareAsync(
                        queue: dlxQueue,
                        durable: true,
                        exclusive: false,
                        autoDelete: false,
                        arguments: null,
                        cancellationToken: ct).ConfigureAwait(false);
                    await _consumerChannel.QueueBindAsync(
                        queue: dlxQueue,
                        exchange: dlxExchange,
                        routingKey: _queueName,
                        cancellationToken: ct).ConfigureAwait(false);
                    queueArgs = new Dictionary<string, object?>
                    {
                        ["x-dead-letter-exchange"] = dlxExchange,
                        ["x-dead-letter-routing-key"] = _queueName
                    };
                }

                await _consumerChannel.QueueDeclareAsync(
                    queue: _queueName,
                    durable: true,
                    exclusive: false,
                    autoDelete: false,
                    arguments: queueArgs,
                    cancellationToken: ct).ConfigureAwait(false);

                // Bind every subscribed routing key before starting consumption so startup traffic is not lost.
                foreach (var (eventName, _) in _subscriptionInfo.EventTypes)
                {
                    await _consumerChannel.QueueBindAsync(
                        queue: _queueName,
                        exchange: ExchangeName,
                        routingKey: eventName,
                        cancellationToken: ct).ConfigureAwait(false);
                }

                var prefetchCount = opts.PrefetchCount > 0 ? opts.PrefetchCount : (ushort)256;
                await _consumerChannel.BasicQosAsync(0, prefetchCount, global: false, cancellationToken: ct)
                    .ConfigureAwait(false);

                var concurrency = Math.Clamp(opts.ConsumerConcurrency, 1, 64);
                var shardCapacity = Math.Max((int)prefetchCount, 64);
                _shardChannels = new Channel<DeliveryWorkItem>[concurrency];
                _workerTasks = new Task[concurrency];
                for (var i = 0; i < concurrency; i++)
                {
                    var shardChannel = Channel.CreateBounded<DeliveryWorkItem>(new BoundedChannelOptions(shardCapacity)
                    {
                        FullMode = BoundedChannelFullMode.Wait,
                        SingleWriter = false,
                        SingleReader = true
                    });
                    _shardChannels[i] = shardChannel;
                    _workerTasks[i] = Task.Run(() => RunDeliveryWorkerAsync(shardChannel.Reader));
                }

                var consumer = new AsyncEventingBasicConsumer(_consumerChannel);
                consumer.ReceivedAsync += OnMessageReceived;

                _consumerTag = await _consumerChannel.BasicConsumeAsync(
                    queue: _queueName,
                    autoAck: false,
                    consumer: consumer,
                    cancellationToken: ct).ConfigureAwait(false);

                logger.LogInformation(
                    "RabbitMQ connection created, queue: {QueueName}, subscriptions: {SubscriptionCount}, prefetch: {PrefetchCount}, shardedConcurrency: {Concurrency}",
                    _queueName,
                    _subscriptionInfo.EventTypes.Count,
                    prefetchCount,
                    concurrency);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error starting RabbitMQ connection");
                await Task.Delay(2000, ct).ConfigureAwait(false);
            }
        }
    }

    private void AttachConsumerChannelHandlers(IChannel channel, CancellationToken ct)
    {
        channel.CallbackExceptionAsync += (_, ea) =>
        {
            logger.LogWarning(ea.Exception, "Error with RabbitMQ consumer channel");
            return Task.CompletedTask;
        };
        channel.ChannelShutdownAsync += (_, ea) =>
        {
            if (!ReferenceEquals(channel, _consumerChannel))
            {
                return Task.CompletedTask;
            }

            Interlocked.Increment(ref _channelGeneration);
            if (!ct.IsCancellationRequested && ea.Initiator != ShutdownInitiator.Application)
            {
                logger.LogWarning(
                    "RabbitMQ consumer channel shut down unexpectedly ({ReplyCode}: {ReplyText}); verifying recovery for queue {QueueName}",
                    ea.ReplyCode,
                    ea.ReplyText,
                    _queueName);
                if (Interlocked.CompareExchange(ref _recreatingConsumer, 1, 0) == 0)
                {
                    _ = Task.Run(() => EnsureConsumerChannelRecoveredAsync(ct), CancellationToken.None);
                }
            }

            return Task.CompletedTask;
        };
    }

    private async Task EnsureConsumerChannelRecoveredAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Give RabbitMQ.Client AutomaticRecovery a moment to reopen the channel on connection-level recovery.
                await Task.Delay(1500, ct).ConfigureAwait(false);

                var conn = _rabbitMQConnection;
                if (conn == null || !conn.IsOpen)
                {
                    continue;
                }

                if (_consumerChannel is { IsOpen: true })
                {
                    return;
                }

                try
                {
                    var opts = rabbitmqOptions.CurrentValue;
                    var newChannel = await conn.CreateChannelAsync(cancellationToken: ct).ConfigureAwait(false);
                    var prefetchCount = opts.PrefetchCount > 0 ? opts.PrefetchCount : (ushort)256;
                    await newChannel.BasicQosAsync(0, prefetchCount, global: false, cancellationToken: ct)
                        .ConfigureAwait(false);

                    var consumer = new AsyncEventingBasicConsumer(newChannel);
                    consumer.ReceivedAsync += OnMessageReceived;

                    AttachConsumerChannelHandlers(newChannel, ct);
                    _consumerChannel = newChannel;
                    Interlocked.Increment(ref _channelGeneration);

                    _consumerTag = await newChannel.BasicConsumeAsync(
                        queue: _queueName,
                        autoAck: false,
                        consumer: consumer,
                        cancellationToken: ct).ConfigureAwait(false);

                    logger.LogInformation(
                        "Recreated RabbitMQ consumer channel for queue {QueueName} (prefetch: {PrefetchCount})",
                        _queueName,
                        prefetchCount);
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to recreate RabbitMQ consumer channel for queue {QueueName}; retrying", _queueName);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            Interlocked.Exchange(ref _recreatingConsumer, 0);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _startupCts?.Cancel();

        if (_consumerChannel is { IsOpen: true } && !string.IsNullOrEmpty(_consumerTag))
        {
            try
            {
                await _consumerChannel.BasicCancelAsync(_consumerTag, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to cancel RabbitMQ consumer");
            }
        }

        foreach (var shard in _shardChannels)
        {
            shard.Writer.TryComplete();
        }

        if (_workerTasks.Length > 0)
        {
            try
            {
                await Task.WhenAll(_workerTasks).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Timed out waiting for RabbitMQ delivery workers to drain");
            }
        }
    }

    private static ResiliencePipeline CreateResiliencePipeline(int retryCount)
    {
        // See https://www.pollydocs.org/strategies/retry.html
        var retryOptions = new RetryStrategyOptions
        {
            ShouldHandle = new PredicateBuilder()
                .Handle<BrokerUnreachableException>()
                .Handle<SocketException>()
                .Handle<AlreadyClosedException>()
                .Handle<OperationInterruptedException>()
                .Handle<IOException>(),
            MaxRetryAttempts = retryCount,
            DelayGenerator = context => ValueTask.FromResult(GenerateDelay(context.AttemptNumber))
        };

        return new ResiliencePipelineBuilder()
            .AddRetry(retryOptions)
            .Build();

        static TimeSpan? GenerateDelay(int attempt)
        {
            return TimeSpan.FromMilliseconds(Math.Min(5000, 200 * Math.Pow(2, attempt)));
        }
    }

    private readonly record struct DeliveryWorkItem(ulong DeliveryTag, long ChannelGeneration, string RoutingKey, byte[] Buffer, int Length);
}