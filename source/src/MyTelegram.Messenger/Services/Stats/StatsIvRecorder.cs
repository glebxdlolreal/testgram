using MyTelegram.Messenger.Services.Stats.Ingestion;

namespace MyTelegram.Messenger.Services.Stats;

/// <summary>
/// Records Instant View (IV) interaction metrics (<c>iv_views</c>, <c>iv_shares</c>) and explicit
/// view-source breakdowns (<c>views</c> category breakdown) into <see cref="IMetricsStore"/>.
/// </summary>
public interface IStatsIvRecorder
{
    /// <summary>Records one or more Instant View page views for a broadcast channel.</summary>
    Task RecordIvViewAsync(long channelId, int? unixDate = null, int count = 1);

    /// <summary>Records one or more Instant View page shares/forwards for a broadcast channel.</summary>
    Task RecordIvShareAsync(long channelId, int? unixDate = null, int count = 1);

    /// <summary>
    /// Records one or more channel post views attributed to a specific discovery source
    /// (e.g. <c>"Followers"</c>, <c>"URL"</c>, <c>"Search"</c>, <c>"Channels"</c>, <c>"Groups"</c>,
    /// <c>"Private chats"</c>, <c>"Other"</c>) feeding <c>views_by_source_graph</c>.
    /// </summary>
    Task RecordViewBySourceAsync(long channelId, string source, int? unixDate = null, int count = 1,
        int? messageId = null);
}

public sealed class StatsIvRecorder(IMetricsStore metricsStore) : IStatsIvRecorder, ITransientDependency
{
    public async Task RecordIvViewAsync(long channelId, int? unixDate = null, int count = 1)
    {
        if (channelId == 0 || count <= 0)
        {
            return;
        }

        var utcDay = StatsIngestionTime.ToUtcDayOrNow(unixDate ?? 0);
        var entity = new StatsEntityKey(StatsEntityType.Channel, channelId, 0);
        await metricsStore.RecordAsync(entity, StatsMetricNames.IvViews, utcDay, count);
    }

    public async Task RecordIvShareAsync(long channelId, int? unixDate = null, int count = 1)
    {
        if (channelId == 0 || count <= 0)
        {
            return;
        }

        var utcDay = StatsIngestionTime.ToUtcDayOrNow(unixDate ?? 0);
        var entity = new StatsEntityKey(StatsEntityType.Channel, channelId, 0);
        await metricsStore.RecordAsync(entity, StatsMetricNames.IvShares, utcDay, count);
    }

    public async Task RecordViewBySourceAsync(long channelId, string source, int? unixDate = null, int count = 1,
        int? messageId = null)
    {
        if (channelId == 0 || count <= 0)
        {
            return;
        }

        var normalizedSource = string.IsNullOrWhiteSpace(source) ? "Other" : source.Trim();
        var utcDay = StatsIngestionTime.ToUtcDayOrNow(unixDate ?? 0);
        var channelEntity = new StatsEntityKey(StatsEntityType.Channel, channelId, 0);
        await metricsStore.RecordAsync(channelEntity, StatsMetricNames.Views, utcDay, count,
            new Dictionary<string, long> { [normalizedSource] = count });

        if (messageId is > 0)
        {
            var messageEntity = new StatsEntityKey(StatsEntityType.Message, channelId, messageId.Value);
            await metricsStore.RecordAsync(messageEntity, StatsMetricNames.Views, utcDay, count);
        }
    }
}
