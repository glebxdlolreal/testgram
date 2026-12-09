namespace MyTelegram.Messenger.Options;

/// <summary>
/// Controls Telegram's 24-hour session freshness guards (<c>FRESH_CHANGE_PHONE_FORBIDDEN</c> and
/// <c>FRESH_RESET_AUTHORISATION_FORBIDDEN</c>). Bind from <c>App:SessionFreshness</c>.
/// </summary>
public sealed class SessionFreshnessOptions
{
    public const string SectionName = "App:SessionFreshness";

    /// <summary>Minimum session age in seconds before changing phone or resetting other sessions (default 24h = 86400).</summary>
    public int MinSessionAgeSeconds { get; set; } = 86400;

    /// <summary>When false, bypasses freshness guards (useful for dev/test environments).</summary>
    public bool EnforceFreshness { get; set; } = true;
}
