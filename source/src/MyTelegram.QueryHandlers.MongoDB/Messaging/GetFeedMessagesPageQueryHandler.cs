using MyTelegram.ReadModel.MongoDB;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using System.Text;

namespace MyTelegram.QueryHandlers.MongoDB.Messaging;

/// <summary>Merge owner-indexed streams in feed order (date, channel, message).</summary>
public sealed class GetFeedMessagesPageQueryHandler(
    IQueryOnlyReadModelStore<MessageReadModel> store,
    IOptions<FeedQueryOptions> options,
    ILogger<GetFeedMessagesPageQueryHandler> logger,
    FeedChannelSnapshotCache cache)
    : IQueryHandler<GetFeedMessagesPageQuery, IReadOnlyCollection<IMessageReadModel>>
{
    public async Task<IReadOnlyCollection<IMessageReadModel>> ExecuteQueryAsync(
        GetFeedMessagesPageQuery query, CancellationToken cancellationToken)
    {
        var maxOffsetScan = Math.Clamp(options.Value.MaxOffsetScan, 1, 100_000);
        if (Math.Abs((long)query.AddOffset) > maxOffsetScan)
            RpcErrors.RpcErrors400.OffsetInvalid.ThrowRpcError();

        var result = new List<IMessageReadModel>(query.Limit);
        var channels = query.Channels;
        var mongoQueries = 0;
        if (channels.Count > 0)
        {
            var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var bucket = Math.Clamp(options.Value.AnchorBucketSeconds, 60, 86_400);
            // The lower bound is fixed to the bucket for determinism across nodes and pages; the upper bound is
            // the bucket end so fresh posts make their channel active. Future posts are absent from the database,
            // so bucketEnd is safe.
            var bucketStart = query.AnchorOverrideSeconds != 0 ? query.AnchorOverrideSeconds : now - now % bucket;
            var bucketEnd = bucketStart + bucket;
            var settingsKey = query.SettingsKey ?? string.Empty;
            var settingsHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(settingsKey)));
            var cacheKey = $"feed-channel-snapshot:{query.UserId}:{query.FilterId}:{bucketStart}:{settingsHash}";
            var snapshotWasCached = cache.TryGet(cacheKey, out FeedChannelSnapshot? snapshot);
            if (!snapshotWasCached)
            {
                var built = await BuildSnapshotAsync(query, cacheKey, bucketStart, bucketEnd, bucket, cancellationToken);
                snapshot = built.Snapshot;
                mongoQueries += built.QueryCount;
            }
            channels = snapshot!.Channels;
            if (snapshotWasCached)
            {
                var current = new HashSet<long>(query.Channels);
                channels = channels.Where(current.Contains).ToList();
                if (channels.Count == 0)
                {
                    if (snapshot.Channels.Count > 0)
                        logger.LogDebug("Feed channel snapshot is empty after membership filter: cached={CachedCount}", snapshot.Channels.Count);
                    var built = await BuildSnapshotAsync(query, cacheKey, bucketStart, bucketEnd, bucket, cancellationToken);
                    snapshot = built.Snapshot;
                    channels = snapshot.Channels;
                    mongoQueries += built.QueryCount;
                }
            }
            query = query with { Channels = channels };
        }

        var maxScan = maxOffsetScan;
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

    private async Task<(FeedChannelSnapshot Snapshot, int QueryCount)> BuildSnapshotAsync(
        GetFeedMessagesPageQuery query, string cacheKey, int bucketStart, int bucketEnd, int bucket,
        CancellationToken cancellationToken)
    {
        var subscribedChannelCount = query.Channels.Count;
        var minDate = bucketStart - Math.Clamp(options.Value.MaxActiveChannelAgeSeconds, 1, int.MaxValue);
        Expression<Func<MessageReadModel, bool>> activeFilter = x => query.Channels.Contains(x.OwnerPeerId) && x.Post &&
            x.ToPeerType == PeerType.Channel && !x.IsQuickReplyMessage && x.Date >= minDate && x.Date <= bucketEnd;
        var activity = await store.GroupByAsync<long, FeedChannelActivity>(activeFilter,
            message => message.OwnerPeerId,
            group => new FeedChannelActivity(group.Key, group.Max(message => message.Date)));
        var activeChannelCount = activity.Count;
        var combined = activity
            .OrderByDescending(channel => channel.LastPostDate)
            .ThenByDescending(channel => channel.ChannelId)
            .ToList();
        var minimumActiveChannels = Math.Min(Math.Max(0, options.Value.MinActiveChannels), subscribedChannelCount);
        var queryCount = 1;
        var fallbackChannelCount = 0;
        if (combined.Count < minimumActiveChannels)
        {
            Expression<Func<MessageReadModel, bool>> fallbackFilter = x => query.Channels.Contains(x.OwnerPeerId) && x.Post &&
                x.ToPeerType == PeerType.Channel && !x.IsQuickReplyMessage && x.Date <= bucketStart;
            var fallbackActivity = await store.GroupByAsync<long, FeedChannelActivity>(fallbackFilter,
                message => message.OwnerPeerId,
                group => new FeedChannelActivity(group.Key, group.Max(message => message.Date)));
            queryCount++;
            combined = combined.Concat(fallbackActivity)
                .GroupBy(channel => channel.ChannelId)
                .Select(group => group.OrderByDescending(channel => channel.LastPostDate).First())
                .OrderByDescending(channel => channel.LastPostDate)
                .ThenByDescending(channel => channel.ChannelId)
                .ToList();
            fallbackChannelCount = combined.Count - activeChannelCount;
        }

        var totalChannelCount = combined.Count;
        var selectedChannels = combined.Take(Math.Clamp(options.Value.MaxActiveChannels, 1, 10_000))
            .Select(channel => channel.ChannelId).ToArray();
        if (totalChannelCount > selectedChannels.Length)
            logger.LogWarning("Feed active channel set truncated: userId={UserId}, total={TotalChannelCount}, kept={KeptChannelCount}",
                query.UserId, totalChannelCount, selectedChannels.Length);
        logger.LogDebug("Feed channel activity: subscriptions={SubscriptionCount}, active={ActiveChannelCount}, fallbackChannels={FallbackChannels}",
            subscribedChannelCount, activeChannelCount, fallbackChannelCount);
        var snapshot = new FeedChannelSnapshot(selectedChannels);
        cache.Set(cacheKey, snapshot, selectedChannels.Length, TimeSpan.FromSeconds(bucket));
        return (snapshot, queryCount);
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
