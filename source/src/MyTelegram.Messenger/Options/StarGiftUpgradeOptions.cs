namespace MyTelegram.Messenger.Options;

/// <summary>
/// Configurable stepped upgrade price schedules for <c>payments.getStarGiftUpgradePreview</c>.
/// Bound from <c>App:StarGiftUpgrade</c>.
/// </summary>
public sealed class StarGiftUpgradeOptions
{
    public const string SectionName = "App:StarGiftUpgrade";

    /// <summary>Optional explicit upgrade price schedules keyed by <c>gift_id</c>.</summary>
    public Dictionary<long, List<StarGiftUpgradeStepConfig>> PerGiftPrices { get; set; } = new();

    /// <summary>Optional explicit upcoming (<c>next_prices</c>) schedules keyed by <c>gift_id</c>.</summary>
    public Dictionary<long, List<StarGiftUpgradeStepConfig>> PerGiftNextPrices { get; set; } = new();

    /// <summary>
    /// Optional default stepped schedule applied relative to the current time when a gift has no
    /// per-gift override. Each entry may specify either an absolute <see cref="UpgradeStars"/> or
    /// a <see cref="PriceMultiplier"/> applied to <c>gift.UpgradeStars</c>.
    /// </summary>
    public List<StarGiftUpgradeStepConfig> DefaultSteps { get; set; } = [];
}

public sealed class StarGiftUpgradeStepConfig
{
    /// <summary>Absolute Unix timestamp for this price step. When &lt;= 0, <see cref="OffsetSeconds"/> from now is used.</summary>
    public int Date { get; set; }

    /// <summary>Offset in seconds from the current Unix time when <see cref="Date"/> is not set.</summary>
    public int OffsetSeconds { get; set; }

    /// <summary>Explicit Stars price for this step. When &lt;= 0, <see cref="PriceMultiplier"/> * base upgrade price is used.</summary>
    public long UpgradeStars { get; set; }

    /// <summary>Multiplier applied to the gift's base <c>UpgradeStars</c> when <see cref="UpgradeStars"/> is not set.</summary>
    public double PriceMultiplier { get; set; } = 1.0;
}
