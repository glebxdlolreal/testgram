namespace MyTelegram.Messenger.Services.Auth;

/// <summary>
/// Enforces per-session <c>encrypted_requests_disabled</c> and <c>call_requests_disabled</c>
/// flags managed via <c>account.changeAuthorizationSettings</c>.
/// </summary>
public interface IDeviceAuthorizationPolicy
{
    Task<bool> HasAnyDeviceAcceptingEncryptedRequestsAsync(long userId, CancellationToken cancellationToken = default);
    Task<bool> HasAnyDeviceAcceptingCallsAsync(long userId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<long>> GetExcludedAuthKeyIdsForEncryptedRequestsAsync(long userId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<long>> GetExcludedAuthKeyIdsForCallsAsync(long userId, CancellationToken cancellationToken = default);
}

public sealed class DeviceAuthorizationPolicy(IQueryProcessor queryProcessor)
    : IDeviceAuthorizationPolicy, ISingletonDependency
{
    public async Task<bool> HasAnyDeviceAcceptingEncryptedRequestsAsync(long userId, CancellationToken cancellationToken = default)
    {
        var devices = await queryProcessor.ProcessAsync(new GetDeviceByUserIdQuery(userId), cancellationToken);
        var active = devices?.Where(d => d.IsActive).ToList();
        if (active == null || active.Count == 0)
        {
            return true;
        }

        return active.Any(d => !d.EncryptedRequestsDisabled);
    }

    public async Task<bool> HasAnyDeviceAcceptingCallsAsync(long userId, CancellationToken cancellationToken = default)
    {
        var devices = await queryProcessor.ProcessAsync(new GetDeviceByUserIdQuery(userId), cancellationToken);
        var active = devices?.Where(d => d.IsActive).ToList();
        if (active == null || active.Count == 0)
        {
            return true;
        }

        return active.Any(d => !d.CallRequestsDisabled);
    }

    public async Task<IReadOnlyList<long>> GetExcludedAuthKeyIdsForEncryptedRequestsAsync(long userId, CancellationToken cancellationToken = default)
    {
        var devices = await queryProcessor.ProcessAsync(new GetDeviceByUserIdQuery(userId), cancellationToken);
        if (devices == null || devices.Count == 0)
        {
            return [];
        }

        return devices
            .Where(d => d.IsActive && d.EncryptedRequestsDisabled)
            .Select(d => d.PermAuthKeyId)
            .ToList();
    }

    public async Task<IReadOnlyList<long>> GetExcludedAuthKeyIdsForCallsAsync(long userId, CancellationToken cancellationToken = default)
    {
        var devices = await queryProcessor.ProcessAsync(new GetDeviceByUserIdQuery(userId), cancellationToken);
        if (devices == null || devices.Count == 0)
        {
            return [];
        }

        return devices
            .Where(d => d.IsActive && d.CallRequestsDisabled)
            .Select(d => d.PermAuthKeyId)
            .ToList();
    }
}
