namespace MyTelegram.Messenger.Services.Interfaces;

/// <summary>
/// Computes a channel or supergroup's <a href="https://corefork.telegram.org/api/boost">boost level</a>
/// from active (unexpired) boosts stored in <c>channel_boosts</c>. Used by <c>premium.getBoostsStatus</c>,
/// <c>channel.level</c> synchronization, and every boost-gated feature.
/// </summary>
public interface IBoostLevelCalculator
{
    /// <summary>Maximum boost level advertised in <c>boosts_channel_level_max</c>.</summary>
    int GetMaxLevel();

    /// <summary>Total active boosts of the channel, honouring each boost's multiplier and ignoring expired boosts.</summary>
    Task<int> GetTotalBoostsAsync(long channelId);

    /// <summary>Current boost level of the channel (0..MaxLevel).</summary>
    Task<int> GetLevelAsync(long channelId);

    /// <summary>Boost level reached with the given number of boosts.</summary>
    int CalculateLevel(int boosts, int participantsCount = 0, bool isMegaGroup = false);

    /// <summary>Total boosts required to reach the given level.</summary>
    int GetBoostsForLevel(int level, int participantsCount = 0, bool isMegaGroup = false);

    /// <summary>
    /// Total boosts required for the next level, or <c>null</c> when <paramref name="level"/> has already
    /// reached <see cref="GetMaxLevel"/>.
    /// </summary>
    int? GetNextLevelBoosts(int level, int participantsCount = 0, bool isMegaGroup = false);
}
