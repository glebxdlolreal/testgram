using EventFlow.Subscribers;

namespace MyTelegram.Messenger.Services.Stats.Ingestion;

/// <summary>
/// Ingestion subscriber for channel message activity (Requirement 10.1): posts, shares/forwards and
/// reactions. Upserts per-day counters into the Metrics_Store, bucketed by the UTC calendar day the event
/// occurred, keyed both by the owning channel and by the individual message so that both aggregate channel
/// statistics and per-message statistics can be derived.
///
/// <para>Only channel-owned messages are recorded — private-chat and small-group traffic does not
/// contribute to channel/supergroup statistics.</para>
///
/// <para><b>Views:</b> per-view increments flow through
/// <c>MessageAggregate.MessageViewsIncrementedEvent2</c>, which carries the owning peer, so each view is
/// attributed to both the channel and the individual post (with an hour-of-day breakdown feeding the
/// top-hours graph). The legacy <c>MessageViewsIncrementedEvent</c> lacked the owner; the post's initial
/// view count is still captured at creation time.</para>
/// </summary>
public sealed class MessageMetricsSubscriber(
    IMetricsStore metricsStore,
    IQueryProcessor? queryProcessor = null)
    : ISubscribeSynchronousTo<MessageAggregate, MessageId, OutboxMessageCreatedEvent>,
        ISubscribeSynchronousTo<MessageAggregate, MessageId, MessageForwardedEvent>,
        ISubscribeSynchronousTo<MessageAggregate, MessageId, MessageReactionsUpdatedEvent>,
        ISubscribeSynchronousTo<MessageAggregate, MessageId, MessageViewsIncrementedEvent2>
{
    public async Task HandleAsync(
        IDomainEvent<MessageAggregate, MessageId, OutboxMessageCreatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var item = domainEvent.AggregateEvent.OutboxMessageItem;
        if (item.ToPeer.PeerType != PeerType.Channel)
        {
            return;
        }

        var channelId = item.ToPeer.PeerId;
        var utcDay = StatsIngestionTime.ToUtcDayOrNow(item.Date);
        var channelEntity = new StatsEntityKey(StatsEntityType.Channel, channelId, 0);
        var messageEntity = new StatsEntityKey(StatsEntityType.Message, channelId, item.MessageId);

        // Channel post/message count (used for supergroup "messages" and post enumeration).
        await metricsStore.RecordAsync(channelEntity, StatsMetricNames.Messages, utcDay, 1);

        // Hour-of-day / weekday activity breakdowns (top-hours and weekdays graphs) and the combined
        // supergroup activity counter.
        var eventTime = item.Date > 0 ? item.Date : StatsIngestionTime.CurrentUnixTime();
        await metricsStore.RecordAsync(channelEntity, StatsMetricNames.MessagesByHour, utcDay, 1,
            new Dictionary<string, long> { [HourKey(eventTime)] = 1 });
        await metricsStore.RecordAsync(channelEntity, StatsMetricNames.MessagesByWeekday, utcDay, 1,
            new Dictionary<string, long> { [WeekdayKey(eventTime)] = 1 });

        // Per-message post date gauge (enables newest-first recent-post ordering).
        await metricsStore.RecordAsync(messageEntity, StatsMetricNames.PostDate, utcDay,
            item.Date > 0 ? item.Date : StatsIngestionTime.CurrentUtcDay());

        // Initial view count captured at post time, recorded against both entities so the channel total
        // stays equal to the sum of its posts' views (subsequent views arrive via the view event).
        // Include a view-source breakdown so views_by_source_graph populates alongside total views.
        if (item.Views is > 0)
        {
            var viewSource = ResolveViewSource(item.FwdHeader);
            await metricsStore.RecordAsync(messageEntity, StatsMetricNames.Views, utcDay, item.Views.Value);
            await metricsStore.RecordAsync(channelEntity, StatsMetricNames.Views, utcDay, item.Views.Value,
                new Dictionary<string, long> { [viewSource] = item.Views.Value });

            if (HasInstantView(item.Media))
            {
                await metricsStore.RecordAsync(channelEntity, StatsMetricNames.IvViews, utcDay, item.Views.Value);
            }
        }

        // Top-poster breakdown keyed by the posting user id (supergroup top posters).
        var posterUserId = item.SenderUserId != 0 ? item.SenderUserId : item.SenderPeer.PeerId;
        if (posterUserId != 0)
        {
            var posterKey = posterUserId.ToString();
            await metricsStore.RecordAsync(channelEntity, StatsMetricNames.TopPosterMessages, utcDay, 1,
                new Dictionary<string, long> { [posterKey] = 1 });

            var chars = item.Message?.Length ?? 0;
            if (chars > 0)
            {
                await metricsStore.RecordAsync(channelEntity, StatsMetricNames.TopPosterChars, utcDay, chars,
                    new Dictionary<string, long> { [posterKey] = chars });
            }
        }
    }

    public async Task HandleAsync(
        IDomainEvent<MessageAggregate, MessageId, MessageForwardedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        // The forwarded (source) message; shares are attributed to the source channel post.
        var source = domainEvent.AggregateEvent.OriginalMessageItem;
        if (source.OwnerPeer.PeerType != PeerType.Channel)
        {
            return;
        }

        var channelId = source.OwnerPeer.PeerId;
        var utcDay = StatsIngestionTime.CurrentUtcDay();
        var channelEntity = new StatsEntityKey(StatsEntityType.Channel, channelId, 0);
        var messageEntity = new StatsEntityKey(StatsEntityType.Message, channelId, source.MessageId);

        await metricsStore.RecordAsync(channelEntity, StatsMetricNames.Shares, utcDay, 1);
        await metricsStore.RecordAsync(messageEntity, StatsMetricNames.Shares, utcDay, 1);

        if (HasInstantView(source.Media))
        {
            await metricsStore.RecordAsync(channelEntity, StatsMetricNames.IvShares, utcDay, 1);
        }
    }

    public async Task HandleAsync(
        IDomainEvent<MessageAggregate, MessageId, MessageReactionsUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var e = domainEvent.AggregateEvent;
        var item = e.MessageItem;
        if (item.ToPeer.PeerType != PeerType.Channel)
        {
            return;
        }

        // The reactions list is the full post-update snapshot; the delta attributable to this event is the
        // acting user's reactions. Reactions are recorded as a per-day activity counter (removals are not
        // decremented).
        var actorReactions = e.Reactions.Where(r => r.UserId == e.RequestInfo.UserId).ToList();
        if (actorReactions.Count == 0)
        {
            return;
        }

        var channelId = item.ToPeer.PeerId;
        var utcDay = StatsIngestionTime.CurrentUtcDay();
        var channelEntity = new StatsEntityKey(StatsEntityType.Channel, channelId, 0);
        var messageEntity = new StatsEntityKey(StatsEntityType.Message, channelId, item.MessageId);

        var emotionBreakdown = new Dictionary<string, long>();
        foreach (var reaction in actorReactions)
        {
            var emotion = GetEmotionKey(reaction);
            emotionBreakdown[emotion] = emotionBreakdown.GetValueOrDefault(emotion) + reaction.Count;
        }

        await metricsStore.RecordAsync(channelEntity, StatsMetricNames.Reactions, utcDay, actorReactions.Sum(r => r.Count),
            emotionBreakdown);
        await metricsStore.RecordAsync(messageEntity, StatsMetricNames.Reactions, utcDay, actorReactions.Sum(r => r.Count),
            emotionBreakdown);
    }

    public async Task HandleAsync(
        IDomainEvent<MessageAggregate, MessageId, MessageViewsIncrementedEvent2> domainEvent,
        CancellationToken cancellationToken)
    {
        var e = domainEvent.AggregateEvent;
        if (e.OwnerPeer.PeerType != PeerType.Channel)
        {
            return;
        }

        var channelId = e.OwnerPeer.PeerId;
        var now = StatsIngestionTime.CurrentUnixTime();
        var utcDay = StatsIngestionTime.ToUtcDay(now);
        var channelEntity = new StatsEntityKey(StatsEntityType.Channel, channelId, 0);
        var messageEntity = new StatsEntityKey(StatsEntityType.Message, channelId, e.MessageId);

        // One event per successfully deduplicated viewer (ChannelMessageViewsAppService); attribute the
        // view to the channel (aggregate views + source breakdown + hour bucket) and the individual post.
        var viewSource = "Followers";
        var hasIv = false;
        if (queryProcessor != null)
        {
            var messageReadModel = await queryProcessor.ProcessAsync(
                new GetMessageByPeerIdAndMessageIdQuery(channelId, e.MessageId), cancellationToken);
            if (messageReadModel != null)
            {
                viewSource = ResolveViewSource(messageReadModel.FwdHeader);
                hasIv = HasInstantView(messageReadModel);
            }
        }

        await metricsStore.RecordAsync(channelEntity, StatsMetricNames.Views, utcDay, 1,
            new Dictionary<string, long> { [viewSource] = 1 });
        await metricsStore.RecordAsync(channelEntity, StatsMetricNames.ViewsByHour, utcDay, 1,
            new Dictionary<string, long> { [HourKey(now)] = 1 });
        await metricsStore.RecordAsync(messageEntity, StatsMetricNames.Views, utcDay, 1);

        if (hasIv)
        {
            await metricsStore.RecordAsync(channelEntity, StatsMetricNames.IvViews, utcDay, 1);
        }
    }

    /// <summary>Hour-of-day breakdown key ("0".."23", UTC) for a Unix-second timestamp.</summary>
    private static string HourKey(long unixTime) => (unixTime % 86_400 / 3_600).ToString();

    /// <summary>Weekday breakdown key ("Monday".."Sunday", UTC) for a Unix-second timestamp.</summary>
    private static string WeekdayKey(long unixTime) =>
        DateTimeOffset.FromUnixTimeSeconds(unixTime).UtcDateTime.DayOfWeek.ToString();

    // Groups a reaction into an emotion category key for reactions-by-emotion breakdowns.
    private static string GetEmotionKey(Reaction reaction)
    {
        if (reaction.IsPaid)
        {
            return "paid";
        }

        if (reaction.CustomEmojiDocumentId.HasValue)
        {
            return $"custom:{reaction.CustomEmojiDocumentId.Value}";
        }

        return string.IsNullOrEmpty(reaction.Emoticon) ? "unknown" : reaction.Emoticon;
    }

    private static string ResolveViewSource(MessageFwdHeader? fwdHeader)
    {
        if (fwdHeader == null)
        {
            return "Followers";
        }

        return fwdHeader.FromId?.PeerType switch
        {
            PeerType.Channel => "Channels",
            PeerType.Chat => "Groups",
            PeerType.User => "Private chats",
            _ => "Other"
        };
    }

    private static bool HasInstantView(IMessageMedia? media) =>
        media is TMessageMediaWebPage { Webpage: MyTelegram.Schema.TWebPage { CachedPage: not null } };

    private static bool HasInstantView(IMessageReadModel readModel)
    {
        if (readModel.Media2 != null)
        {
            return HasInstantView(readModel.Media2);
        }

        if (readModel.Media is { Length: > 0 })
        {
            try
            {
                return HasInstantView(readModel.Media.ToTObject<IMessageMedia>());
            }
            catch
            {
                return false;
            }
        }

        return false;
    }
}
