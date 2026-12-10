using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MyTelegram.Core;

public class MessageQueueProcessor<TData> : IMessageQueueProcessor<TData>, IDisposable
{
    private const int DefaultMaxInFlightItems = 4096;
    private static readonly TimeSpan IdleTimeSpan = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan IdleCheckInterval = TimeSpan.FromMinutes(1);

    private readonly IDataProcessor<TData> _dataProcessor;
    private readonly ILogger<MessageQueueProcessor<TData>> _logger;
    private readonly ConcurrentDictionary<long, QueueItem> _queues = [];
    private readonly SemaphoreSlim _inFlightLimiter;
    private readonly CancellationTokenSource _stoppingCts = new();
    private volatile bool _isStopping;
    private long _lastDropWarnTicks;
    private long _droppedSinceLastWarn;

    private CancellationToken _cancellationToken = CancellationToken.None;

    [ActivatorUtilitiesConstructor]
    public MessageQueueProcessor(
        IDataProcessor<TData> dataProcessor,
        ILogger<MessageQueueProcessor<TData>> logger)
        : this(dataProcessor, logger, DefaultMaxInFlightItems)
    {
    }

    public MessageQueueProcessor(
        IDataProcessor<TData> dataProcessor,
        ILogger<MessageQueueProcessor<TData>> logger,
        int maxInFlightItems)
    {
        _dataProcessor = dataProcessor;
        _logger = logger;
        var limit = Math.Max(maxInFlightItems, 1);
        _inFlightLimiter = new SemaphoreSlim(limit, limit);
        // One timer releases idle queues, instead of one timer per enqueued message
        _ = ReleaseIdleQueuesLoopAsync();
    }

    public void Enqueue(TData data, long key)
    {
        if (_isStopping)
        {
            DisposeDataIfNeeded(data);
            return;
        }

        if (!_inFlightLimiter.Wait(0))
        {
            DisposeDataIfNeeded(data);
            var dropped = Interlocked.Increment(ref _droppedSinceLastWarn);
            var now = Environment.TickCount64;
            var prev = Volatile.Read(ref _lastDropWarnTicks);
            if (now - prev >= 1000 && Interlocked.CompareExchange(ref _lastDropWarnTicks, now, prev) == prev)
            {
                var count = Interlocked.Exchange(ref _droppedSinceLastWarn, 0);
                _logger.LogWarning(
                    "MessageQueueProcessor<{DataType}> in-flight limit reached; dropped {DroppedCount} item(s) (latest key: {QueueKey})",
                    typeof(TData).Name,
                    Math.Max(count, dropped),
                    key);
            }

            return;
        }

        if (!TryEnqueueInternal(new QueuedItem(data, true), key))
        {
            _inFlightLimiter.Release();
            DisposeDataIfNeeded(data);
        }
    }

    private static void DisposeDataIfNeeded(TData data)
    {
        if (data is IMayHaveMemoryOwner mayHaveMemoryOwner)
        {
            mayHaveMemoryOwner.MemoryOwner?.Dispose();
        }
    }

    public async ValueTask EnqueueAsync(TData data, long key, CancellationToken cancellationToken = default)
    {
        if (_isStopping || _stoppingCts.IsCancellationRequested || _cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            if (cancellationToken.CanBeCanceled)
            {
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, _stoppingCts.Token, _cancellationToken);
                await _inFlightLimiter.WaitAsync(linkedCts.Token).ConfigureAwait(false);
            }
            else if (_cancellationToken.CanBeCanceled)
            {
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                    _stoppingCts.Token, _cancellationToken);
                await _inFlightLimiter.WaitAsync(linkedCts.Token).ConfigureAwait(false);
            }
            else
            {
                await _inFlightLimiter.WaitAsync(_stoppingCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_isStopping || _stoppingCts.IsCancellationRequested || _cancellationToken.IsCancellationRequested)
        {
            return;
        }

        var enqueued = false;
        try
        {
            enqueued = TryEnqueueInternal(new QueuedItem(data, true), key);
        }
        finally
        {
            if (!enqueued)
            {
                _inFlightLimiter.Release();
            }
        }
    }

    private bool TryEnqueueInternal(QueuedItem item, long key)
    {
        if (_isStopping)
        {
            return false;
        }

        while (true)
        {
            var queue = _queues.GetOrAdd(key, _ => new QueueItem(Channel.CreateUnbounded<QueuedItem>()));
            queue.LastActivityTimestamp = Environment.TickCount64;

            if (Interlocked.CompareExchange(ref queue.Started, 1, 0) == 0)
            {
                queue.RunnerTask = ProcessAsync(queue, key);
            }

            Interlocked.Increment(ref queue.PendingCount);
            if (queue.Channel.Writer.TryWrite(item))
            {
                queue.LastActivityTimestamp = Environment.TickCount64;
                return true;
            }

            Interlocked.Decrement(ref queue.PendingCount);

            if (_isStopping)
            {
                return false;
            }

            // The queue was released (completed) concurrently, remove it if still present and retry with a new one
            _queues.TryRemove(new KeyValuePair<long, QueueItem>(key, queue));
        }
    }

    public Task ProcessAsync(CancellationToken cancellationToken = default)
    {
        _cancellationToken = cancellationToken;
        return Task.CompletedTask;
    }

    public async Task CompleteAndDrainAsync(CancellationToken cancellationToken = default)
    {
        _isStopping = true;
        _stoppingCts.Cancel();
        var tasks = new List<Task>();
        foreach (var kv in _queues)
        {
            kv.Value.Channel.Writer.TryComplete();
            if (kv.Value.RunnerTask != null)
            {
                tasks.Add(kv.Value.RunnerTask);
            }
        }

        if (tasks.Count > 0)
        {
            await Task.WhenAll(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ReleaseIdleQueuesLoopAsync()
    {
        using var timer = new PeriodicTimer(IdleCheckInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_stoppingCts.Token).ConfigureAwait(false))
            {
                try
                {
                    var now = Environment.TickCount64;
                    var idleMilliseconds = (long)IdleTimeSpan.TotalMilliseconds;
                    foreach (var kv in _queues)
                    {
                        if (Volatile.Read(ref kv.Value.PendingCount) == 0 &&
                            now - kv.Value.LastActivityTimestamp > idleMilliseconds &&
                            _queues.TryRemove(kv))
                        {
                            // Items written before completion are still processed by the reader
                            kv.Value.Channel.Writer.TryComplete();
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to release idle queues. DataType: {DataType}", typeof(TData).Name);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    public void Dispose()
    {
        _isStopping = true;
        _stoppingCts.Cancel();
        _stoppingCts.Dispose();
        _inFlightLimiter.Dispose();
    }

    private async Task ProcessAsync(QueueItem queueItem, long queueKey)
    {
        var channel = queueItem.Channel;
        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(_cancellationToken))
            {
                try
                {
                    await _dataProcessor.ProcessAsync(
                        item.Data,
                        _cancellationToken);
                }
                catch (OperationCanceledException)
                    when (_cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to process the queued item. DataType: {DataType}, QueueKey: {QueueKey}", typeof(TData).Name, queueKey);
                }
                finally
                {
                    queueItem.LastActivityTimestamp = Environment.TickCount64;
                    Interlocked.Decrement(ref queueItem.PendingCount);
                    if (item.HasPermit)
                    {
                        _inFlightLimiter.Release();
                    }
                }
            }
        }
        catch (OperationCanceledException)
            when (_cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            if (_cancellationToken.IsCancellationRequested || _isStopping)
            {
                while (channel.Reader.TryRead(out var remaining))
                {
                    Interlocked.Decrement(ref queueItem.PendingCount);
                    DisposeDataIfNeeded(remaining.Data);
                    if (remaining.HasPermit)
                    {
                        _inFlightLimiter.Release();
                    }
                }
            }
        }
    }

    public readonly record struct QueuedItem(TData Data, bool HasPermit);

    public sealed class QueueItem(Channel<QueuedItem> channel)
    {
        public int Started;
        public int PendingCount;

        public Channel<QueuedItem> Channel { get; } = channel;

        public Task? RunnerTask { get; set; }

        private long _lastActivityTimestamp = Environment.TickCount64;
        public long LastActivityTimestamp
        {
            get => Volatile.Read(ref _lastActivityTimestamp);
            set => Volatile.Write(ref _lastActivityTimestamp, value);
        }
    }
}