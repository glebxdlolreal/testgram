namespace MyTelegram.GatewayServer.Services;

/// <summary>
/// Holds short-lived per-<c>auth_key_id</c> queues for HTTP/HTTPS MTProto sessions so responses
/// and pushed updates that arrive between consecutive HTTP / <c>http_wait</c> POST requests are
/// buffered and delivered on the client's next poll instead of being dropped.
/// </summary>
public interface IMtProtoHttpSessionStore
{
    void RegisterAuthKey(long authKeyId);
    bool TryEnqueue(long authKeyId, EncryptedMessageResponse response);
    bool TryDequeue(long authKeyId, [NotNullWhen(true)] out EncryptedMessageResponse? response);
    ValueTask<EncryptedMessageResponse?> WaitForResponseAsync(long authKeyId, CancellationToken cancellationToken);
}

public sealed class MtProtoHttpSessionStore : IMtProtoHttpSessionStore, ISingletonDependency
{
    private const int MaxBufferedPerSession = 64;
    private static readonly TimeSpan SessionIdleTtl = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<long, HttpSessionQueue> _sessions = new();

    public void RegisterAuthKey(long authKeyId)
    {
        if (authKeyId == 0)
        {
            return;
        }

        var queue = _sessions.GetOrAdd(authKeyId, static _ => new HttpSessionQueue());
        queue.Touch();
        SweepIfNeeded();
    }

    public bool TryEnqueue(long authKeyId, EncryptedMessageResponse response)
    {
        if (authKeyId == 0 || !_sessions.TryGetValue(authKeyId, out var queue))
        {
            return false;
        }

        if (DateTime.UtcNow - queue.LastActiveUtc > SessionIdleTtl)
        {
            if (_sessions.TryRemove(authKeyId, out var expired))
            {
                DrainAndDispose(expired);
            }

            return false;
        }

        queue.Touch();
        if (queue.Channel.Writer.TryWrite(response))
        {
            return true;
        }

        // Queue is full: evict oldest entry and explicitly dispose its MemoryOwner so pooled buffers never leak.
        if (queue.Channel.Reader.TryRead(out var evicted))
        {
            evicted.MemoryOwner?.Dispose();
        }

        return queue.Channel.Writer.TryWrite(response);
    }

    public bool TryDequeue(long authKeyId, [NotNullWhen(true)] out EncryptedMessageResponse? response)
    {
        response = null;
        if (authKeyId == 0 || !_sessions.TryGetValue(authKeyId, out var queue))
        {
            return false;
        }

        queue.Touch();
        return queue.Channel.Reader.TryRead(out response);
    }

    public async ValueTask<EncryptedMessageResponse?> WaitForResponseAsync(long authKeyId, CancellationToken cancellationToken)
    {
        if (authKeyId == 0)
        {
            return null;
        }

        var queue = _sessions.GetOrAdd(authKeyId, static _ => new HttpSessionQueue());
        queue.Touch();
        try
        {
            if (await queue.Channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)
                && queue.Channel.Reader.TryRead(out var response))
            {
                queue.Touch();
                return response;
            }
        }
        catch (OperationCanceledException)
        {
        }

        return null;
    }

    private void SweepIfNeeded()
    {
        if (_sessions.Count <= 1024)
        {
            return;
        }

        var cutoff = DateTime.UtcNow - SessionIdleTtl;
        foreach (var kv in _sessions)
        {
            if (kv.Value.LastActiveUtc < cutoff && _sessions.TryRemove(kv.Key, out var removed))
            {
                DrainAndDispose(removed);
            }
        }
    }

    private static void DrainAndDispose(HttpSessionQueue queue)
    {
        queue.Channel.Writer.TryComplete();
        while (queue.Channel.Reader.TryRead(out var item))
        {
            item.MemoryOwner?.Dispose();
        }
    }

    private sealed class HttpSessionQueue
    {
        private long _lastActiveTicks = DateTime.UtcNow.Ticks;

        public Channel<EncryptedMessageResponse> Channel { get; } =
            System.Threading.Channels.Channel.CreateBounded<EncryptedMessageResponse>(
                new BoundedChannelOptions(MaxBufferedPerSession)
                {
                    FullMode = BoundedChannelFullMode.DropWrite,
                    SingleReader = false,
                    SingleWriter = false
                });

        public DateTime LastActiveUtc => new(Interlocked.Read(ref _lastActiveTicks), DateTimeKind.Utc);

        public void Touch() => Interlocked.Exchange(ref _lastActiveTicks, DateTime.UtcNow.Ticks);
    }
}
