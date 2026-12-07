namespace MyTelegram.Messenger.Options;

/// <summary>
/// Configuration for <a href="https://corefork.telegram.org/api/takeout">Telegram Takeout API</a> sessions.
/// </summary>
public class TakeoutOptions
{
    public const string SectionName = "App:Takeout";

    /// <summary>How long an initialized takeout session remains valid before expiring.</summary>
    public int SessionTtlDays { get; set; } = 7;

    /// <summary>
    /// Optional security delay in seconds (<c>420 TAKEOUT_INIT_DELAY_%d</c>) enforced when a freshly
    /// authorized session initializes a takeout while other active sessions exist. Defaults to 0
    /// (disabled) for self-hosted deployments; set to 86400 for Telegram production parity.
    /// </summary>
    public int InitDelaySeconds { get; set; }

    /// <summary>
    /// Age threshold in seconds below which a session is considered fresh for <see cref="InitDelaySeconds"/>.
    /// </summary>
    public int SessionFreshnessSeconds { get; set; } = 86400;

    /// <summary>
    /// Message ID span per split range returned by <c>messages.getSplitRanges</c> when a user's
    /// personal mailbox spans more than one range.
    /// </summary>
    public int SplitRangeSize { get; set; } = 100_000;
}
