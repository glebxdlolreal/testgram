using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Boosts;

namespace MyTelegram.Messenger.Services.Impl;

/// <summary>
/// Dynamic Telegram-style boost level calculator supporting levels <c>0..boosts_channel_level_max</c> (100).
/// Each level requires <c>max(1, subscribers / divisor)</c> boosts (<c>250</c> for broadcast channels,
/// <c>25</c> for supergroups), so small chats advance by 1 boost per level while large ones scale with
/// their audience and every TDLib invariant (<c>current_level_boosts &lt;= boosts &lt; next_level_boosts</c>,
/// <c>next_level_boosts == null</c> at max level) always holds.
/// See https://corefork.telegram.org/api/boost
/// </summary>
public class BoostLevelCalculator(
    IMongoDatabase mongoDatabase,
    IAppConfigHelper? appConfigHelper = null,
    IChannelAppService? channelAppService = null) : IBoostLevelCalculator, ITransientDependency
{
    public const int DefaultMaxLevel = 100;
    private const int ChannelSubscribersPerBoostStep = 250;
    private const int SupergroupMembersPerBoostStep = 25;

    public int GetMaxLevel()
    {
        var configured = appConfigHelper?.GetInt32Value("boosts_channel_level_max", DefaultMaxLevel) ?? DefaultMaxLevel;
        return Math.Max(1, configured);
    }

    public async Task<int> GetTotalBoostsAsync(long channelId)
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var boosts = await mongoDatabase.GetCollection<BsonDocument>(BoostSlotHelper.CollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("ChannelId", channelId))
            .ToListAsync();

        var total = 0;
        foreach (var doc in boosts)
        {
            var parsed = BoostDocumentReader.Parse(doc);
            if (parsed.IsActive(now))
            {
                total += parsed.Multiplier;
            }
        }

        return total;
    }

    public async Task<int> GetLevelAsync(long channelId)
    {
        var totalBoosts = await GetTotalBoostsAsync(channelId);
        var participantsCount = 0;
        var isMegaGroup = false;
        if (channelAppService != null)
        {
            var channel = await channelAppService.GetAsync((long?)channelId);
            if (channel != null)
            {
                participantsCount = channel.ParticipantsCount ?? 0;
                isMegaGroup = !channel.Broadcast;
            }
        }

        return CalculateLevel(totalBoosts, participantsCount, isMegaGroup);
    }

    public int CalculateLevel(int boosts, int participantsCount = 0, bool isMegaGroup = false)
    {
        if (boosts <= 0)
        {
            return 0;
        }

        var step = GetStep(participantsCount, isMegaGroup);
        var maxLevel = GetMaxLevel();
        return Math.Clamp(boosts / step, 0, maxLevel);
    }

    public int GetBoostsForLevel(int level, int participantsCount = 0, bool isMegaGroup = false)
    {
        var clampedLevel = Math.Clamp(level, 0, GetMaxLevel());
        return clampedLevel * GetStep(participantsCount, isMegaGroup);
    }

    public int? GetNextLevelBoosts(int level, int participantsCount = 0, bool isMegaGroup = false)
    {
        var maxLevel = GetMaxLevel();
        if (level >= maxLevel)
        {
            return null;
        }

        var nextLevel = Math.Max(0, level) + 1;
        return nextLevel * GetStep(participantsCount, isMegaGroup);
    }

    public static int GetStep(int participantsCount, bool isMegaGroup)
    {
        var divisor = isMegaGroup ? SupergroupMembersPerBoostStep : ChannelSubscribersPerBoostStep;
        return Math.Max(1, Math.Max(0, participantsCount) / divisor);
    }
}
