using EventFlow.Subscribers;
using MyTelegram.Messenger.Services.Stats.Ingestion;

namespace MyTelegram.Messenger.Services.Stats;

/// <summary>
/// EventFlow subscriber that records supergroup moderation and invitation counters into
/// <see cref="IMetricsStore"/> to populate <c>stats.megagroupStats.top_admins</c> and
/// <c>stats.megagroupStats.top_inviters</c>.
/// </summary>
public sealed class ModerationMetricsSubscriber(
    IMetricsStore metricsStore,
    IChannelAppService channelAppService,
    ILogger<ModerationMetricsSubscriber> logger)
    : ISubscribeAsynchronousTo<MessageAggregate, MessageId, ChannelMessageDeletedEvent>,
        ISubscribeAsynchronousTo<ChannelMemberAggregate, ChannelMemberId, ChannelMemberBannedRightsChangedEvent>,
        ISubscribeAsynchronousTo<ChannelMemberAggregate, ChannelMemberId, ChannelMemberCreatedEvent>
{
    public async Task HandleAsync(
        IDomainEvent<MessageAggregate, MessageId, ChannelMessageDeletedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var e = domainEvent.AggregateEvent;
        var actorUserId = e.RequestInfo.UserId;
        if (e.ChannelId == 0 || actorUserId <= 0)
        {
            return;
        }

        var channel = await channelAppService.GetAsync((long?)e.ChannelId);
        if (channel == null || !channel.MegaGroup)
        {
            return;
        }

        // Only count deletions performed by the creator or a channel administrator toward top_admins.
        var isAdmin = channel.CreatorId == actorUserId
                      || channel.AdminList.Any(a => a.UserId == actorUserId);
        if (!isAdmin)
        {
            return;
        }

        var utcDay = StatsIngestionTime.CurrentUtcDay();
        var channelEntity = new StatsEntityKey(StatsEntityType.Channel, e.ChannelId, 0);
        var adminKey = actorUserId.ToString();

        await metricsStore.RecordAsync(channelEntity, StatsMetricNames.TopAdminDeleted, utcDay, 1,
            new Dictionary<string, long> { [adminKey] = 1 });

        logger.LogDebug(
            "Recorded top-admin message deletion stat: channelId={ChannelId}, adminId={AdminId}, msgId={MsgId}",
            e.ChannelId, actorUserId, e.MessageId);
    }

    public async Task HandleAsync(
        IDomainEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberBannedRightsChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var e = domainEvent.AggregateEvent;
        var adminId = e.AdminId > 0 ? e.AdminId : e.RequestInfo.UserId;
        if (e.ChannelId == 0 || adminId <= 0)
        {
            return;
        }

        // Ignore unbans / unrestricts.
        if (!e.Kicked && (!e.Banned || e.RemovedFromBanned))
        {
            return;
        }

        var channel = await channelAppService.GetAsync((long?)e.ChannelId);
        if (channel == null || !channel.MegaGroup)
        {
            return;
        }

        var utcDay = StatsIngestionTime.CurrentUtcDay();
        var channelEntity = new StatsEntityKey(StatsEntityType.Channel, e.ChannelId, 0);
        var adminKey = adminId.ToString();

        // When ViewMessages is banned, ChannelMemberAggregate sets both Kicked=true and Banned=true.
        // Record full removals under TopAdminKicked and non-kick restrictions under TopAdminBanned.
        var metric = e.Kicked ? StatsMetricNames.TopAdminKicked : StatsMetricNames.TopAdminBanned;
        await metricsStore.RecordAsync(channelEntity, metric, utcDay, 1,
            new Dictionary<string, long> { [adminKey] = 1 });

        logger.LogDebug(
            "Recorded top-admin moderation stat: channelId={ChannelId}, adminId={AdminId}, metric={Metric}",
            e.ChannelId, adminId, metric);
    }

    public async Task HandleAsync(
        IDomainEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberCreatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var e = domainEvent.AggregateEvent;
        if (e.IsBroadcast || e.ChannelId == 0 || e.InviterId <= 0 || e.InviterId == e.UserId)
        {
            return;
        }

        var channel = await channelAppService.GetAsync((long?)e.ChannelId);
        if (channel == null || !channel.MegaGroup)
        {
            return;
        }

        var utcDay = StatsIngestionTime.ToUtcDayOrNow(e.Date);
        var channelEntity = new StatsEntityKey(StatsEntityType.Channel, e.ChannelId, 0);
        var inviterKey = e.InviterId.ToString();

        await metricsStore.RecordAsync(channelEntity, StatsMetricNames.TopInviterInvitations, utcDay, 1,
            new Dictionary<string, long> { [inviterKey] = 1 });

        logger.LogDebug(
            "Recorded top-inviter stat: channelId={ChannelId}, inviterId={InviterId}, userId={UserId}",
            e.ChannelId, e.InviterId, e.UserId);
    }
}
