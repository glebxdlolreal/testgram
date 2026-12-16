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

public sealed record BotFatherWebRequest(Guid CorrelationId, long OwnerId, long ExpiresAt, BotFatherCommand Command);

public sealed record BotFatherCommand(string Action, long BotId = 0, string Value = "", string Extra = "",
    string Language = "", string Scope = "Default", bool? Enabled = null, BotFatherAppDraft? App = null,
    BotFatherProfile? Profile = null);

public sealed record BotFatherProfile(string Title, string About, string Description, string Userpic = "", string WelcomePicture = "");

public sealed record BotFatherAppDraft(string Title, string Description, string Url, string ShortName, string Picture = "");

public static class BotFatherUpload
{
    public const string MediaPath = "/botfather/media/";
    public const int MaxBytes = 5 * 1024 * 1024;
    public static bool IsTarget(string target) => target is "bot_userpic" or "welcome_msg_pic" or "game_pic";
    public static bool IsId(string id) => id is { Length: 32 } && Guid.TryParseExact(id, "N", out _);
    public static string Input(long owner, string id) => $"botfather:raw:{owner}:{id}";
    public static string Preview(string id) => $"botfather:preview:{id}";
}
