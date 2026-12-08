using MyTelegram.Core;
using MyTelegram.EventBus;

namespace MyTelegram.MyPortal.Services;

public sealed record DeleteAccountResult(bool Ok, int StatusCode, string? ErrorText);

public interface IPortalAccountDeletionService
{
    Task<DeleteAccountResult> DeleteAccountAsync(PortalSession session, string? reason, CancellationToken cancellationToken = default);
}

public sealed class PortalAccountDeletionService(
    IEventBus eventBus,
    IPortalCommandWaiter commandWaiter,
    IPortalAuthService authService,
    ILogger<PortalAccountDeletionService> logger) : IPortalAccountDeletionService
{
    public async Task<DeleteAccountResult> DeleteAccountAsync(
        PortalSession session,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        var trimmedReason = (reason ?? string.Empty).Trim();
        if (trimmedReason.Length > 512)
        {
            trimmedReason = trimmedReason[..512];
        }

        var correlationId = Guid.NewGuid();
        var result = await commandWaiter.WaitForResultAsync(
            correlationId,
            () => eventBus.PublishAsync(new WebPortalDeleteAccountRequestedEvent(correlationId, session.UserId, trimmedReason)),
            cancellationToken);

        if (string.Equals(result, "ok", StringComparison.Ordinal))
        {
            await authService.RevokeSessionAsync(session.Token, cancellationToken);
            logger.LogInformation("Deleted account {UserId} via web portal", session.UserId);
            return new DeleteAccountResult(true, StatusCodes.Status200OK, null);
        }

        if (string.Equals(result, "error:PROTECTED_ACCOUNT", StringComparison.Ordinal))
        {
            return new DeleteAccountResult(false, StatusCodes.Status403Forbidden, "This account cannot be deleted.");
        }

        if (string.Equals(result, "error:ACCOUNT_NOT_FOUND", StringComparison.Ordinal))
        {
            await authService.RevokeSessionAsync(session.Token, cancellationToken);
            return new DeleteAccountResult(false, StatusCodes.Status404NotFound, "Account not found.");
        }

        logger.LogWarning("Web portal deletion failed for user {UserId}: {Result}", session.UserId, result ?? "timeout");
        return new DeleteAccountResult(false, StatusCodes.Status503ServiceUnavailable, "Could not delete the account right now. Please try again.");
    }
}
