using MyTelegram.ApiApps;
using MyTelegram.Services.ApiApps;

namespace MyTelegram.Messenger.Services.ApiApps;

/// <summary>
/// Server-side <c>api_id</c>/<c>api_hash</c> registry and validator backing
/// <see href="https://corefork.telegram.org/api/obtaining_api_id"/>.
/// </summary>
public interface IApiAppService : IApiAppLookup
{
    /// <summary>
    /// Ensures MongoDB indexes, counter seed, and built-in official client apps exist.
    /// </summary>
    Task EnsureInitializedAndSeededAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates an <c>(api_id, api_hash)</c> pair for auth RPC methods
    /// (<c>auth.sendCode</c>, <c>auth.exportLoginToken</c>, <c>auth.importBotAuthorization</c>,
    /// <c>auth.importWebTokenAuthorization</c>, <c>auth.initPasskeyLogin</c>).
    /// Throws <c>400 API_ID_INVALID</c>, <c>400 API_ID_PUBLISHED_FLOOD</c>, or
    /// <c>400 PHONE_NUMBER_APP_SIGNUP_FORBIDDEN</c> on failure.
    /// </summary>
    Task<ApiAppSummary?> ValidateAuthAppAsync(
        int apiId,
        string? apiHash,
        bool requireSignUpPermission = false,
        bool checkPublishedFlood = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates an <c>api_id</c> passed in <c>initConnection</c>.
    /// Throws <c>400 CONNECTION_API_ID_INVALID</c> on failure.
    /// </summary>
    Task<ApiAppSummary?> ValidateConnectionApiIdAsync(
        int apiId,
        CancellationToken cancellationToken = default);
}
