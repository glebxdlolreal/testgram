using Microsoft.Extensions.Options;
using MyTelegram.ApiApps;
using StackExchange.Redis;

namespace MyTelegram.MyPortal.Services;

/// <summary>
/// Awaits completion of a command published to <c>messenger-command-server</c> over RabbitMQ via a
/// correlated Redis key + pub/sub notification.
/// </summary>
public interface IPortalCommandWaiter
{
    Task<string?> WaitForResultAsync(Guid correlationId, Func<Task> publishAction, CancellationToken cancellationToken, TimeSpan minimumTimeout);
    Task<string?> WaitForResultAsync(Guid correlationId, Func<Task> publishAction, CancellationToken cancellationToken = default);
}

public sealed class RedisPortalCommandWaiter(
    IConnectionMultiplexer redis,
    IOptions<PortalOptions> options) : IPortalCommandWaiter
{
    public Task<string?> WaitForResultAsync(Guid correlationId, Func<Task> publishAction, CancellationToken cancellationToken = default)
        => WaitForResultAsync(correlationId, publishAction, cancellationToken, TimeSpan.FromSeconds(1));

    public async Task<string?> WaitForResultAsync(
        Guid correlationId,
        Func<Task> publishAction,
        CancellationToken cancellationToken, TimeSpan minimumTimeout)
    {
        var id = correlationId.ToString("N");
        var key = ApiAppConsts.CommandResultKeyPrefix + id;
        var channel = RedisChannel.Literal(ApiAppConsts.CommandResultChannelPrefix + id);
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscriber = redis.GetSubscriber();

        void Handler(RedisChannel _, RedisValue value)
        {
            if (value.HasValue)
            {
                tcs.TrySetResult(value.ToString());
            }
        }

        await subscriber.SubscribeAsync(channel, Handler);
        try
        {
            await publishAction();

            // Check the key in case command-server finished before subscription stabilized.
            var db = redis.GetDatabase();
            var existing = await db.StringGetAsync(key);
            if (existing.HasValue)
            {
                return existing.ToString();
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(minimumTimeout.TotalMilliseconds, options.Value.CommandTimeoutMs)));
            using var reg = timeoutCts.Token.Register(() => tcs.TrySetResult(null));

            var result = await tcs.Task;
            if (result != null)
            {
                return result;
            }

            var finalCheck = await db.StringGetAsync(key);
            return finalCheck.HasValue ? finalCheck.ToString() : null;
        }
        finally
        {
            await subscriber.UnsubscribeAsync(channel, Handler);
        }
    }
}
