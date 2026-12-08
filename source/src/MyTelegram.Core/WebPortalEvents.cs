namespace MyTelegram.Core;

/// <summary>
/// Requests <c>messenger-command-server</c> to deliver a web-portal login confirmation code from
/// service account <c>777000</c> and publish completion status to Redis under <see cref="CorrelationId"/>.
/// </summary>
public sealed record WebPortalLoginCodeRequestedEvent(
    Guid CorrelationId,
    long UserId,
    string Code,
    string Domain,
    string BrandName,
    string PreferredLang);

/// <summary>
/// Requests <c>messenger-command-server</c> to permanently delete an account via
/// <c>IAccountDeletionService</c> and publish completion status to Redis under <see cref="CorrelationId"/>.
/// </summary>
public sealed record WebPortalDeleteAccountRequestedEvent(
    Guid CorrelationId,
    long UserId,
    string Reason);

/// <summary>
/// Broadcasts that an entry in <c>api_apps</c> was created, updated, or revoked so all messenger
/// processes immediately drop its cached copy. <c>ApiId == 0</c> clears the entire cache.
/// </summary>
public sealed record ApiAppCacheInvalidatedEvent(int ApiId);
