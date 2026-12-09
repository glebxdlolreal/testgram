using System.Collections.Concurrent;
using MyTelegram.Domain.Aggregates.Device;

namespace MyTelegram.Messenger.Services.Auth;

/// <summary>
/// Throttled tracker that refreshes <c>DeviceReadModel.DateActive</c> via EventFlow commands so
/// <see cref="SessionExpiryBackgroundService"/> has accurate inactivity timestamps without issuing
/// a command on every RPC.
/// </summary>
public interface ISessionActivityTracker
{
    Task RecordActivityAsync(long permAuthKeyId, CancellationToken cancellationToken = default);
}

public sealed class SessionActivityTracker(
    ICommandBus commandBus,
    ILogger<SessionActivityTracker> logger)
    : ISessionActivityTracker, ISingletonDependency
{
    private const int DefaultThrottleSeconds = 900; // 15 minutes
    private readonly ConcurrentDictionary<long, int> _lastRecordedUnix = new();
    private readonly int _throttleSeconds;

    internal SessionActivityTracker(ICommandBus commandBus, ILogger<SessionActivityTracker> logger, int throttleSeconds)
        : this(commandBus, logger)
    {
        _throttleSeconds = Math.Max(0, throttleSeconds);
    }

    private int ThrottleSeconds => _throttleSeconds > 0 ? _throttleSeconds : DefaultThrottleSeconds;

    public async Task RecordActivityAsync(long permAuthKeyId, CancellationToken cancellationToken = default)
    {
        if (permAuthKeyId == 0)
        {
            return;
        }

        var now = DateTime.UtcNow.ToTimestamp();
        if (_lastRecordedUnix.TryGetValue(permAuthKeyId, out var last) && now - last < ThrottleSeconds)
        {
            return;
        }

        _lastRecordedUnix[permAuthKeyId] = now;
        try
        {
            await commandBus.PublishAsync(
                new UpdateDeviceDateActiveCommand(DeviceId.Create(permAuthKeyId), now),
                cancellationToken);
        }
        catch (Exception ex)
        {
            // Keep activity tracking best-effort: never fail an RPC if a transient device hasn't been created yet.
            logger.LogDebug(ex, "Skipped DateActive update for permAuthKeyId {PermAuthKeyId}", permAuthKeyId);
        }
    }
}
