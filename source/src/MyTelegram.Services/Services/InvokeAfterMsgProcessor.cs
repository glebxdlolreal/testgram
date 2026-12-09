using System.Collections.Concurrent;
using System.Globalization;
using System.Threading;
using System.Threading.Channels;
using EventFlow.Core;
using EventFlow.Exceptions;
using MyTelegram.Schema;
using MyTelegram.Services.Extensions;
using StackExchange.Redis;

namespace MyTelegram.Services.Services;

public class InvokeAfterMsgProcessor : IInvokeAfterMsgProcessor, ISingletonDependency
{
    private const string RedisCompletionChannel = "mytelegram:invoke_after_msg:completed";
    private const string RedisCompletedKeyPrefix = "mytelegram:completed_msg:";
    private static readonly TimeSpan DefaultEntryTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CompletedKeyTtl = TimeSpan.FromMinutes(2);

    private readonly IHandlerHelper _handlerHelper;
    private readonly IObjectMessageSender _objectMessageSender;
    private readonly ILogger<InvokeAfterMsgProcessor> _logger;
    private readonly IConnectionMultiplexer? _redis;
    private readonly TimeSpan _entryTtl;

    private const int MaxRecentMessageIds = 100000;
    private readonly object _recentLock = new();
    private readonly Queue<long> _recentQueue = new();
    private readonly HashSet<long> _recentSet = new();
    // Multiple requests may wait on the exact same dependency MsgId.
    private readonly ConcurrentDictionary<long, ConcurrentBag<PendingSingleWait>> _requests = new();
    private readonly System.Threading.Channels.Channel<long> _completedReqMsgIds = Channel.CreateUnbounded<long>();

    // Maps each still-pending dependency message id -> the multi-wait items blocked on it.
    private readonly ConcurrentDictionary<long, ConcurrentBag<MultiWaitItem>> _multiWaits = new();

    public InvokeAfterMsgProcessor(
        IHandlerHelper handlerHelper,
        IObjectMessageSender objectMessageSender,
        ILogger<InvokeAfterMsgProcessor> logger,
        IConnectionMultiplexer? redis = null)
        : this(handlerHelper, objectMessageSender, logger, redis, DefaultEntryTtl)
    {
    }

    internal InvokeAfterMsgProcessor(
        IHandlerHelper handlerHelper,
        IObjectMessageSender objectMessageSender,
        ILogger<InvokeAfterMsgProcessor> logger,
        IConnectionMultiplexer? redis,
        TimeSpan entryTtl)
    {
        _handlerHelper = handlerHelper;
        _objectMessageSender = objectMessageSender;
        _logger = logger;
        _redis = redis;
        _entryTtl = entryTtl > TimeSpan.Zero ? entryTtl : DefaultEntryTtl;
    }

    public void AddToRecentMessageIdList(long messageId)
    {
        if (messageId == 0)
        {
            return;
        }

        AddRecentMessageId(messageId);
        PublishCompletionToRedis(messageId);
    }

    public bool ExistsInRecentMessageId(long messageId)
    {
        if (ContainsRecentMessageId(messageId))
        {
            return true;
        }

        if (_redis != null && messageId != 0)
        {
            try
            {
                if (_redis.GetDatabase().KeyExists(RedisCompletedKeyPrefix + messageId.ToString("x")))
                {
                    AddRecentMessageId(messageId);
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Redis ExistsInRecentMessageId check failed for msgId={MsgId}", messageId);
            }
        }

        return false;
    }

    private void AddRecentMessageId(long messageId)
    {
        lock (_recentLock)
        {
            if (_recentSet.Add(messageId))
            {
                _recentQueue.Enqueue(messageId);
                while (_recentQueue.Count > MaxRecentMessageIds)
                {
                    var evicted = _recentQueue.Dequeue();
                    _recentSet.Remove(evicted);
                }
            }
        }
    }

    private bool ContainsRecentMessageId(long messageId)
    {
        lock (_recentLock)
        {
            return _recentSet.Contains(messageId);
        }
    }

    public void Enqueue(long reqMsgId, IRequestInput input, IObject query)
    {
        var item = new PendingSingleWait(input, query, DateTime.UtcNow);
        var bag = _requests.GetOrAdd(reqMsgId, static _ => new ConcurrentBag<PendingSingleWait>());
        bag.Add(item);

        // Close enqueue/complete race: if reqMsgId completed just before bag.Add, execute now.
        if (ExistsInRecentMessageId(reqMsgId) && item.TryMarkExecuted())
        {
            _ = ExecuteDeferredAsync(item.Input, item.Query);
        }
    }

    public void EnqueueAfterMsgs(IReadOnlyList<long> dependencyMsgIds, IRequestInput input, IObject query)
    {
        if (dependencyMsgIds.Count == 0)
        {
            var immediate = new MultiWaitItem(input, query, dependencyMsgIds, DateTime.UtcNow);
            if (immediate.TryMarkExecuted())
            {
                ExecuteMultiWaitItem(immediate);
            }

            return;
        }

        var item = new MultiWaitItem(input, query, dependencyMsgIds, DateTime.UtcNow);

        foreach (var id in dependencyMsgIds)
        {
            var bag = _multiWaits.GetOrAdd(id, static _ => new ConcurrentBag<MultiWaitItem>());
            bag.Add(item);
        }

        // Re-check each dependency after registration to close the enqueue/complete race.
        foreach (var id in dependencyMsgIds)
        {
            if (ExistsInRecentMessageId(id) && item.RemoveDependency(id))
            {
                ExecuteMultiWaitItem(item);
                break;
            }
        }
    }

    private void CompleteMultiWaits(long reqMsgId)
    {
        if (!_multiWaits.TryRemove(reqMsgId, out var items))
        {
            return;
        }

        foreach (var item in items)
        {
            if (item.RemoveDependency(reqMsgId))
            {
                ExecuteMultiWaitItem(item);
            }
        }
    }

    private void ExecuteMultiWaitItem(MultiWaitItem item)
    {
        _ = ExecuteDeferredAsync(item.Input, item.Query);
    }

    /// <summary>
    /// Runs a deferred inner query and delivers either its rpc_result or a TRpcError to the caller
    /// so an RpcException or unsupported constructor never hangs the client waiting for a response.
    /// </summary>
    private async Task ExecuteDeferredAsync(IRequestInput input, IObject query)
    {
        try
        {
            IObjectHandler? handler;
            try
            {
                if (!_handlerHelper.TryGetHandler(query.ConstructorId, out handler))
                {
                    await SendRpcErrorAsync(input, 400, "INPUT_CONSTRUCTOR_INVALID").ConfigureAwait(false);
                    return;
                }
            }
            catch (NotImplementedException)
            {
                await SendRpcErrorAsync(input, 400, "INPUT_CONSTRUCTOR_INVALID").ConfigureAwait(false);
                return;
            }

            var result = await handler.HandleAsync(input, query)!.ConfigureAwait(false);
            if (result != null!)
            {
                await _objectMessageSender.SendMessageToPeerAsync(input.ToRequestInfo(), result).ConfigureAwait(false);
            }
        }
        catch (RpcException rpcEx)
        {
            _logger.LogWarning(
                "InvokeAfterMsg(s) deferred RPC error: reqMsgId={ReqMsgId}, errorCode={ErrorCode}, message={ErrorMessage}",
                input.ReqMsgId,
                rpcEx.RpcError.ErrorCode,
                rpcEx.RpcError.Message);
            await SendRpcErrorAsync(input, rpcEx.RpcError.ErrorCode, rpcEx.RpcError.Message).ConfigureAwait(false);
        }
        catch (NotImplementedException)
        {
            await SendRpcErrorAsync(input, MyTelegramConsts.InternalErrorCode, "API NotImplemented").ConfigureAwait(false);
        }
        catch (DomainError)
        {
            await SendRpcErrorAsync(input, MyTelegramConsts.InternalErrorCode, MyTelegramConsts.InternalErrorMessage).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "InvokeAfterMsg(s) deferred execution failed for reqMsgId={ReqMsgId}", input.ReqMsgId);
            await SendRpcErrorAsync(input, MyTelegramConsts.InternalErrorCode, MyTelegramConsts.InternalErrorMessage).ConfigureAwait(false);
        }
        finally
        {
            if (input.ReqMsgId != 0)
            {
                await AddCompletedReqMsgIdAsync(input.ReqMsgId).ConfigureAwait(false);
            }
        }
    }

    private Task SendRpcErrorAsync(IRequestInput input, int errorCode, string errorMessage)
    {
        var rpcResult = new TRpcResult
        {
            ReqMsgId = input.ReqMsgId,
            Result = new TRpcError
            {
                ErrorCode = errorCode,
                ErrorMessage = errorMessage
            }
        };
        return _objectMessageSender.SendMessageToPeerAsync(input.ToRequestInfo(), rpcResult);
    }

    internal int EvictExpired(DateTime utcNow)
    {
        var cutoff = utcNow - _entryTtl;
        var evicted = 0;

        foreach (var kv in _requests)
        {
            var hasLive = false;
            var allExpiredOrDone = true;
            foreach (var item in kv.Value)
            {
                if (item.IsExecuted)
                {
                    continue;
                }

                if (item.CreatedAtUtc <= cutoff)
                {
                    if (item.TryMarkExecuted())
                    {
                        evicted++;
                    }
                }
                else
                {
                    hasLive = true;
                    allExpiredOrDone = false;
                }
            }

            if (allExpiredOrDone && !hasLive)
            {
                _requests.TryRemove(kv.Key, out _);
            }
        }

        foreach (var kv in _multiWaits)
        {
            var allExpiredOrDone = true;
            foreach (var item in kv.Value)
            {
                if (item.IsExecuted)
                {
                    continue;
                }

                if (item.CreatedAtUtc <= cutoff)
                {
                    if (item.TryMarkExecuted())
                    {
                        evicted++;
                    }
                }
                else
                {
                    allExpiredOrDone = false;
                }
            }

            if (allExpiredOrDone)
            {
                _multiWaits.TryRemove(kv.Key, out _);
            }
        }

        if (evicted > 0)
        {
            _logger.LogDebug("Evicted {Count} expired InvokeAfterMsg(s) wait entries", evicted);
        }

        return evicted;
    }

    public ValueTask AddCompletedReqMsgIdAsync(long reqMsgId)
    {
        if (reqMsgId == 0)
        {
            return ValueTask.CompletedTask;
        }

        AddRecentMessageId(reqMsgId);
        PublishCompletionToRedis(reqMsgId);
        return _completedReqMsgIds.Writer.WriteAsync(reqMsgId);
    }

    public async Task ProcessAsync(CancellationToken cancellationToken = default)
    {
        ISubscriber? subscriber = null;
        var channel = RedisChannel.Literal(RedisCompletionChannel);
        Action<RedisChannel, RedisValue>? handler = null;

        if (_redis != null)
        {
            try
            {
                subscriber = _redis.GetSubscriber();
                handler = (_, value) =>
                {
                    if (long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var msgId)
                        && msgId != 0)
                    {
                        AddRecentMessageId(msgId);
                        _completedReqMsgIds.Writer.TryWrite(msgId);
                    }
                };
                await subscriber.SubscribeAsync(channel, handler).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not subscribe to Redis InvokeAfterMsg completion channel");
                subscriber = null;
            }
        }

        using var evictionTimer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Clamp(_entryTtl.TotalSeconds / 2, 1, 60)));
        var evictionTask = RunEvictionLoopAsync(evictionTimer, cancellationToken);

        try
        {
            while (await _completedReqMsgIds.Reader
                       .WaitToReadAsync(cancellationToken)
                       .ConfigureAwait(false))
            {
                while (_completedReqMsgIds.Reader.TryRead(out var reqMsgId))
                {
                    try
                    {
                        await HandleAsync(reqMsgId).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                        when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "InvokeAfterMsg failed.");
                    }
                }
            }
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            evictionTimer.Dispose();
            try
            {
                await evictionTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            if (subscriber != null && handler != null)
            {
                try
                {
                    await subscriber.UnsubscribeAsync(channel, handler).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
    }

    private async Task RunEvictionLoopAsync(PeriodicTimer timer, CancellationToken cancellationToken)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                EvictExpired(DateTime.UtcNow);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void PublishCompletionToRedis(long reqMsgId)
    {
        if (_redis == null || reqMsgId == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var db = _redis.GetDatabase();
                await db.StringSetAsync(
                    RedisCompletedKeyPrefix + reqMsgId.ToString("x"),
                    "1",
                    CompletedKeyTtl,
                    flags: CommandFlags.FireAndForget).ConfigureAwait(false);
                await _redis.GetSubscriber().PublishAsync(
                    RedisChannel.Literal(RedisCompletionChannel),
                    reqMsgId.ToString(CultureInfo.InvariantCulture),
                    CommandFlags.FireAndForget).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to publish InvokeAfterMsg completion for reqMsgId={ReqMsgId}", reqMsgId);
            }
        });
    }

    public async Task HandleAsync(long reqMsgId)
    {
        // Service any multi-id (invokeAfterMsgs) deferrals waiting on this id.
        CompleteMultiWaits(reqMsgId);

        if (_requests.TryRemove(reqMsgId, out var items))
        {
            List<Task>? tasks = null;
            foreach (var item in items)
            {
                if (!item.TryMarkExecuted())
                {
                    continue;
                }

                tasks ??= [];
                tasks.Add(ExecuteDeferredAsync(item.Input, item.Query));
            }

            if (tasks is { Count: > 0 })
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
        }
    }

    public Task<IObject> HandleAsync(IRequestInput input, IObject query)
    {
        if (!_handlerHelper.TryGetHandler(query.ConstructorId, out var handler))
        {
            throw new NotSupportedException($"Not supported query:{query.ConstructorId:x2}");
        }

        return handler.HandleAsync(input, query);
    }

    private sealed class PendingSingleWait(IRequestInput input, IObject query, DateTime createdAtUtc)
    {
        private int _executed;

        public IRequestInput Input { get; } = input;
        public IObject Query { get; } = query;
        public DateTime CreatedAtUtc { get; } = createdAtUtc;
        public bool IsExecuted => Volatile.Read(ref _executed) != 0;

        public bool TryMarkExecuted() => Interlocked.CompareExchange(ref _executed, 1, 0) == 0;
    }

    private sealed class MultiWaitItem
    {
        private readonly HashSet<long> _remaining;
        private readonly object _lock = new();
        private int _executed;

        public MultiWaitItem(IRequestInput input, IObject query, IEnumerable<long> dependencyMsgIds, DateTime createdAtUtc)
        {
            Input = input;
            Query = query;
            CreatedAtUtc = createdAtUtc;
            _remaining = [.. dependencyMsgIds];
        }

        public IRequestInput Input { get; }
        public IObject Query { get; }
        public DateTime CreatedAtUtc { get; }
        public bool IsExecuted => Volatile.Read(ref _executed) != 0;

        public bool RemoveDependency(long id)
        {
            lock (_lock)
            {
                _remaining.Remove(id);
                if (_remaining.Count != 0)
                {
                    return false;
                }
            }

            return TryMarkExecuted();
        }

        public bool TryMarkExecuted() => Interlocked.CompareExchange(ref _executed, 1, 0) == 0;
    }
}
