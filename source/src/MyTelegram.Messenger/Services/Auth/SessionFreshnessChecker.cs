using Microsoft.Extensions.Options;
using MyTelegram.Messenger.Options;

namespace MyTelegram.Messenger.Services.Auth;

/// <summary>
/// Enforces Telegram's 24-hour session freshness checks for sensitive account operations
/// (<c>account.sendChangePhoneCode</c>, <c>account.changePhone</c>, <c>account.resetAuthorization</c>).
/// </summary>
public interface ISessionFreshnessChecker
{
    Task EnsureFreshForChangePhoneAsync(IRequestInput input, CancellationToken cancellationToken = default);
    Task EnsureFreshForResetAuthorizationAsync(IRequestInput input, CancellationToken cancellationToken = default);
}

public sealed class SessionFreshnessChecker(
    IQueryProcessor queryProcessor,
    IOptionsMonitor<SessionFreshnessOptions> options)
    : ISessionFreshnessChecker, ISingletonDependency
{
    public Task EnsureFreshForChangePhoneAsync(IRequestInput input, CancellationToken cancellationToken = default) =>
        EnsureFreshCoreAsync(input, RpcErrors.RpcErrors406.FreshChangePhoneForbidden, cancellationToken);

    public Task EnsureFreshForResetAuthorizationAsync(IRequestInput input, CancellationToken cancellationToken = default) =>
        EnsureFreshCoreAsync(input, RpcErrors.RpcErrors406.FreshResetAuthorisationForbidden, cancellationToken);

    private async Task EnsureFreshCoreAsync(IRequestInput input, RpcError error, CancellationToken cancellationToken)
    {
        var opts = options.CurrentValue;
        if (!opts.EnforceFreshness || opts.MinSessionAgeSeconds <= 0 || input.PermAuthKeyId == 0)
        {
            return;
        }

        var currentDevice = await queryProcessor.ProcessAsync(
            new GetDeviceByAuthKeyIdQuery(input.PermAuthKeyId),
            cancellationToken);

        if (currentDevice == null || currentDevice.DateCreated <= 0)
        {
            return;
        }

        var now = DateTime.UtcNow.ToTimestamp();
        if (now - currentDevice.DateCreated < opts.MinSessionAgeSeconds)
        {
            error.ThrowRpcError();
        }
    }
}
