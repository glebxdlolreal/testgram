using MyTelegram.ReadModel.MongoDB;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;

namespace MyTelegram.QueryHandlers.MongoDB.Messaging;

/// <summary>Merge owner-indexed streams in feed order (date, channel, message).</summary>
public sealed class GetFeedMessagesPageQueryHandler(
    IQueryOnlyReadModelStore<MessageReadModel> store,
    IOptions<FeedQueryOptions> options,
    ILogger<GetFeedMessagesPageQueryHandler> logger)
    : IQueryHandler<GetFeedMessagesPageQuery, IReadOnlyCollection<IMessageReadModel>>
{
    public async Task<IReadOnlyCollection<IMessageReadModel>> ExecuteQueryAsync(
        GetFeedMessagesPageQuery query, CancellationToken cancellationToken)
    {
        if (Math.Abs((long)query.AddOffset) > options.Value.MaxOffsetScan)
            RpcErrors.RpcErrors400.OffsetInvalid.ThrowRpcError();

        var result = new List<IMessageReadModel>(query.Limit);
        var channels = query.Channels;
        var maxActiveChannels = Math.Clamp(options.Value.MaxActiveChannels, 1, 10_000);
        var mongoQueries = 0;
        if (channels.Count > 0)
        {
            var subscribedChannelCount = channels.Count;
            var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var minDate = now - Math.Clamp(options.Value.MaxActiveChannelAgeSeconds, 1, int.MaxValue);
            Expression<Func<MessageReadModel, bool>> activeFilter = x => channels.Contains(x.OwnerPeerId) && x.Post &&
                x.ToPeerType == PeerType.Channel && !x.IsQuickReplyMessage && x.Date >= minDate && x.Date <= now;
            mongoQueries++;
            var activity = await store.GroupByAsync<long, FeedChannelActivity>(activeFilter,
                message => message.OwnerPeerId,
                group => new FeedChannelActivity(group.Key, group.Max(message => message.Date)));
            channels = activity.OrderByDescending(channel => channel.LastPostDate)
                .ThenByDescending(channel => channel.ChannelId).Take(maxActiveChannels)
                .Select(channel => channel.ChannelId).ToArray();
            var activeChannelCount = channels.Count;
            var minimumActiveChannels = Math.Min(Math.Max(0, options.Value.MinActiveChannels), subscribedChannelCount);
            var fallbackChannelCount = 0;
            if (channels.Count < minimumActiveChannels)
            {
                Expression<Func<MessageReadModel, bool>> fallbackFilter = x => query.Channels.Contains(x.OwnerPeerId) && x.Post &&
                    x.ToPeerType == PeerType.Channel && !x.IsQuickReplyMessage;
                mongoQueries++;
                var fallbackActivity = await store.GroupByAsync<long, FeedChannelActivity>(fallbackFilter,
                    message => message.OwnerPeerId,
                    group => new FeedChannelActivity(group.Key, group.Max(message => message.Date)));
                var combined = activity.Concat(fallbackActivity)
                    .GroupBy(channel => channel.ChannelId)
                    .Select(group => group.OrderByDescending(channel => channel.LastPostDate).First())
                    .OrderByDescending(channel => channel.LastPostDate)
                    .ThenByDescending(channel => channel.ChannelId)
                    .Take(maxActiveChannels)
                    .ToArray();
                fallbackChannelCount = combined.Length - activeChannelCount;
                channels = combined.Select(channel => channel.ChannelId).ToArray();
            }
            logger.LogDebug("Feed channel activity: subscriptions={SubscriptionCount}, active={ActiveChannelCount}, fallback={FallbackChannelCount}",
                subscribedChannelCount, activeChannelCount, fallbackChannelCount);
            query = query with { Channels = channels };
        }

        var maxScan = Math.Clamp(options.Value.MaxOffsetScan, 1, 100_000);
        if (query.Offset != null && query.AddOffset < 0)
        {
            // add_offset is applied to the inclusive offset position, so -1 starts at the
            // offset itself and larger negative values walk toward newer posts.
            var distance = -(long)query.AddOffset;
            MessageReadModel? start = null;
            long skipped = 0;
            await foreach (var post in MergeAsync(query, true, cancellationToken, () => mongoQueries++, includeOffset: true))
            {
                skipped++;
                start = post;
                if (skipped >= distance || skipped >= maxScan)
                {
                    break;
                }
            }

            if (start == null || skipped < distance && skipped < maxScan)
            {
                query = query with { Offset = null, AddOffset = 0 };
            }
            else
            {
                result.Add(start);
                query = query with
                {
                    Offset = new FeedCursor(start.Date, start.OwnerPeerId, start.MessageId),
                    AddOffset = 0
                };
            }
        }
        else if (query.AddOffset > maxScan)
        {
            MessageReadModel? start = null;
            long skipped = 0;
            await foreach (var post in MergeAsync(query, false, cancellationToken, () => mongoQueries++))
            {
                skipped++;
                start = post;
                if (skipped >= maxScan) break;
            }

            if (start == null)
            {
                logger.LogDebug("Feed merge completed: channels={ChannelCount}, mongoQueries={MongoQueryCount}",
                    channels.Count, mongoQueries);
                return result;
            }

            query = query with
            {
                Offset = new FeedCursor(start.Date, start.OwnerPeerId, start.MessageId),
                AddOffset = 0
            };
        }

        if (result.Count < query.Limit)
        {
            var skip = Math.Max(0, query.AddOffset);
            await foreach (var post in MergeAsync(query, false, cancellationToken, () => mongoQueries++))
            {
                if (skip-- > 0) continue;
                result.Add(post);
                if (result.Count == query.Limit) break;
            }
        }
        logger.LogDebug("Feed merge completed: channels={ChannelCount}, mongoQueries={MongoQueryCount}",
            channels.Count, mongoQueries);
        return result;
    }

    private async IAsyncEnumerable<MessageReadModel> MergeAsync(GetFeedMessagesPageQuery query, bool ascending,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct, Action onFind,
        bool includeOffset = false)
    {
        var direction = ascending ? SortType.Ascending : SortType.Descending;
        var sort = new SortOptions<MessageReadModel>(x => x.Date, direction).ThenBy(x => x.MessageId, direction);
        var batch = Math.Min(16, query.Limit);
        var order = Comparer<(int Date, long PeerId, int MessageId)>.Create((a, b) =>
        {
            var comparison = a.Date.CompareTo(b.Date);
            if (comparison == 0) comparison = a.PeerId.CompareTo(b.PeerId);
            if (comparison == 0) comparison = a.MessageId.CompareTo(b.MessageId);
            return ascending ? comparison : -comparison;
        });
        var heap = new PriorityQueue<Queue<MessageReadModel>, (int, long, int)>(order);

        async Task<Queue<MessageReadModel>> Fetch(long owner, FeedCursor? last)
        {
            Expression<Func<MessageReadModel, bool>> filter = x => x.OwnerPeerId == owner && x.Post &&
                x.ToPeerType == PeerType.Channel && !x.IsQuickReplyMessage;
            if (query.Max is { } max) filter = filter.And(Before(owner, max, true));
            if (query.Min is { } min) filter = filter.And(After(owner, min, true));
            if (query.Offset is { } offset)
                filter = filter.And(ascending ? After(owner, offset, includeOffset) : Before(owner, offset, false));
            if (last is { } cursor)
                filter = filter.And(ascending ? After(owner, cursor, false) : Before(owner, cursor, false));
            onFind();
            return new Queue<MessageReadModel>(await store.FindAsync(filter, 0, batch, sort: sort, cancellationToken: ct));
        }

        void Enqueue(Queue<MessageReadModel> rows)
        {
            if (rows.TryPeek(out var head)) heap.Enqueue(rows, (head.Date, head.OwnerPeerId, head.MessageId));
        }

        foreach (var chunk in query.Channels.Chunk(8))
            foreach (var rows in await Task.WhenAll(chunk.Select(id => Fetch(id, null))))
                Enqueue(rows);

        while (heap.TryDequeue(out var stream, out _))
        {
            ct.ThrowIfCancellationRequested();
            var post = stream.Dequeue();
            yield return post;
            if (stream.Count == 0)
                stream = await Fetch(post.OwnerPeerId, new FeedCursor(post.Date, post.OwnerPeerId, post.MessageId));
            Enqueue(stream);
        }
    }

    private static Expression<Func<MessageReadModel, bool>> Before(long owner, FeedCursor p, bool inclusive)
    {
        if (owner < p.PeerId) return x => x.Date <= p.Date;
        if (owner > p.PeerId) return x => x.Date < p.Date;
        return inclusive ? x => x.Date < p.Date || x.Date == p.Date && x.MessageId <= p.MessageId
                         : x => x.Date < p.Date || x.Date == p.Date && x.MessageId < p.MessageId;
    }

    private static Expression<Func<MessageReadModel, bool>> After(long owner, FeedCursor p, bool inclusive)
    {
        if (owner > p.PeerId) return x => x.Date >= p.Date;
        if (owner < p.PeerId) return x => x.Date > p.Date;
        return inclusive ? x => x.Date > p.Date || x.Date == p.Date && x.MessageId >= p.MessageId
                         : x => x.Date > p.Date || x.Date == p.Date && x.MessageId > p.MessageId;
    }

    private sealed record FeedChannelActivity(long ChannelId, int LastPostDate);
}
