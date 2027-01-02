using System.Linq.Expressions;
using EventFlow.ReadStores;
using MyTelegram.EventFlow.ReadStores;
using MyTelegram.Queries;
using MyTelegram.QueryHandlers.MongoDB.Messaging;
using MyTelegram.ReadModel.MongoDB;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;

namespace MyTelegram.Messenger.Tests.Feed;

public sealed class GetFeedMessagesPageQueryHandlerTests
{
    [Fact]
    public async Task Cursor_and_add_offset_preserve_global_feed_order()
    {
        var posts = new[]
        {
            Post(10, 1, 100),
            Post(10, 2, 90),
            Post(20, 1, 100),
            Post(20, 2, 80)
        };
        var handler = new GetFeedMessagesPageQueryHandler(new MessageStore(posts),
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions { MaxActiveChannelAgeSeconds = int.MaxValue }),
            NullLogger<GetFeedMessagesPageQueryHandler>.Instance, NewCache());

        var page = await handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery(
            [10, 20], null, null, new FeedCursor(100, 20, 1), 0, 10), CancellationToken.None);
        Assert.Equal([(10L, 1), (10L, 2), (20L, 2)], page.Select(post => (post.OwnerPeerId, post.MessageId)));

        var shiftedOlder = await handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery(
            [10, 20], null, null, new FeedCursor(100, 10, 1), 1, 10), CancellationToken.None);
        Assert.Equal([(20L, 2)], shiftedOlder.Select(post => (post.OwnerPeerId, post.MessageId)));

        var shiftedNewer = await handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery(
            [10, 20], null, null, new FeedCursor(90, 10, 2), -2, 3), CancellationToken.None);
        Assert.Equal([(10L, 1), (10L, 2), (20L, 2)],
            shiftedNewer.Select(post => (post.OwnerPeerId, post.MessageId)));
    }

    [Fact]
    public async Task Huge_negative_offset_is_rejected()
    {
        var posts = Enumerable.Range(1, 40).Select(id => Post(10, id, id)).ToArray();
        var store = new MessageStore(posts);
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions
            {
                MaxOffsetScan = 10,
                MaxActiveChannelAgeSeconds = int.MaxValue
            }),
            NullLogger<GetFeedMessagesPageQueryHandler>.Instance, NewCache());

        var error = await Should.ThrowAsync<RpcException>(() => handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery(
            [10], null, null, new FeedCursor(1, 10, 1), int.MinValue, 3), CancellationToken.None));

        Assert.Equal(400, error.RpcError.ErrorCode);
        Assert.Equal("OFFSET_INVALID", error.RpcError.Message);
        Assert.Equal(0, store.FindCalls);
        Assert.Equal(0, store.GroupByCalls);
    }

    [Fact]
    public async Task Offset_within_limit_still_works()
    {
        var posts = Enumerable.Range(1, 10_010).Select(id => Post(10, id, id)).ToArray();
        var store = new MessageStore(posts);
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions
            {
                MaxActiveChannelAgeSeconds = int.MaxValue
            }),
            NullLogger<GetFeedMessagesPageQueryHandler>.Instance, NewCache());

        var page = await handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery(
            [10], null, null, new FeedCursor(1, 10, 1), -9_999, 3), CancellationToken.None);

        Assert.Equal([9_999, 9_998, 9_997], page.Select(post => post.MessageId));
        Assert.True(store.FindCalls > 0);
    }

    [Fact]
    public async Task Zero_max_offset_scan_still_allows_small_offsets()
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var store = new MessageStore([Post(10, 1, now), Post(10, 2, now - 1)]);
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions
            {
                MaxOffsetScan = 0,
                MaxActiveChannelAgeSeconds = int.MaxValue,
                MinActiveChannels = 0
            }), NullLogger<GetFeedMessagesPageQueryHandler>.Instance, NewCache());

        var page = await handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery(
            [10], null, null, null, 1, 1), CancellationToken.None);

        page.Select(post => post.MessageId).ShouldBe([2]);
        store.GroupByCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Two_thousand_channels_are_limited_to_the_most_recent_active_channels()
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var posts = Enumerable.Range(1, 2_000).Select(id => Post(id, 1, now - 2_000 + id)).ToArray();
        var store = new MessageStore(posts);
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions
            {
                MaxActiveChannels = 25,
                MaxActiveChannelAgeSeconds = 10_000
            }),
            NullLogger<GetFeedMessagesPageQueryHandler>.Instance, NewCache());

        var page = await handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery(
            Enumerable.Range(1, 2_000).Select(id => (long)id).ToArray(), null, null, null, 0, 1),
            CancellationToken.None);

        Assert.Single(page);
        Assert.Equal(25, store.FindCalls);
        Assert.Equal(1, store.GroupByCalls);
    }

    [Fact]
    public async Task Old_posts_are_returned_when_no_channel_is_active()
    {
        var oldDate = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 40 * 24 * 60 * 60;
        var store = new MessageStore([Post(10, 1, oldDate)]);
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions { MinActiveChannels = 20 }),
            NullLogger<GetFeedMessagesPageQueryHandler>.Instance, NewCache());

        var page = await handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery(
            [10], null, null, null, 0, 10), CancellationToken.None);

        Assert.Equal([1], page.Select(post => post.MessageId));
        Assert.Equal(2, store.GroupByCalls);
    }

    [Fact]
    public async Task Fallback_not_executed_when_active_channels_enough()
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var anchor = now - now % 600;
        var posts = Enumerable.Range(1, 5).Select(id => Post(id, 1, anchor - id)).ToArray();
        var store = new MessageStore(posts);
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions()),
            NullLogger<GetFeedMessagesPageQueryHandler>.Instance, NewCache());

        await handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery(
            Enumerable.Range(1, 100).Select(id => (long)id).ToArray(), null, null, null, 0, 1),
            CancellationToken.None);

        store.GroupByCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Fallback_uses_minimum_three_by_default()
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var anchor = now - now % 600;
        var store = new MessageStore([Post(10, 1, anchor - 1), Post(20, 1, anchor - 2)]);
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions()),
            NullLogger<GetFeedMessagesPageQueryHandler>.Instance, NewCache());

        await handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery(
            Enumerable.Range(1, 100).Select(id => (long)id).ToArray(), null, null, null, 0, 1),
            CancellationToken.None);

        store.GroupByCalls.ShouldBe(2);
    }

    [Fact]
    public async Task Same_cursor_yields_same_channel_set()
    {
        var reference = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var store = new MessageStore([Post(10, 1, reference - 10), Post(20, 1, reference - 20)]);
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions
            {
                MaxActiveChannels = 1,
                MinActiveChannels = 0
            }), NullLogger<GetFeedMessagesPageQueryHandler>.Instance, NewCache());
        var query = new GetFeedMessagesPageQuery([10, 20], new FeedCursor(reference, 20, 1), null, null, 0, 1,
            UserId: 55, SettingsKey: "false:", AnchorOverrideSeconds: reference);

        var first = await handler.ExecuteQueryAsync(query, CancellationToken.None);
        store.Add(Post(20, 2, reference - 1));
        var second = await handler.ExecuteQueryAsync(query, CancellationToken.None);

        Assert.Equal([10L], first.Select(post => post.OwnerPeerId));
        Assert.Equal(first.Select(post => post.OwnerPeerId), second.Select(post => post.OwnerPeerId));
        Assert.Equal(1, store.GroupByCalls);
    }

    [Fact]
    public async Task Two_pages_share_the_same_channel_set()
    {
        var reference = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var store = new MessageStore([
            Post(10, 1, reference - 86_400),
            Post(10, 2, reference - 3 * 86_400),
            Post(20, 1, reference - 2 * 86_400)
        ]);
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions
            {
                MaxActiveChannels = 1,
                MinActiveChannels = 0
            }),
            NullLogger<GetFeedMessagesPageQueryHandler>.Instance, NewCache());
        var firstQuery = new GetFeedMessagesPageQuery([10, 20], null, null, null, 0, 1,
            UserId: 55, SettingsKey: "false:");
        var first = await handler.ExecuteQueryAsync(firstQuery, CancellationToken.None);
        var second = await handler.ExecuteQueryAsync(firstQuery with
        {
            Max = new FeedCursor(reference - 2 * 86_400, 10, 1)
        }, CancellationToken.None);

        Assert.Equal([10L], first.Select(post => post.OwnerPeerId));
        Assert.Equal([10L], second.Select(post => post.OwnerPeerId));
        store.GroupByCalls.ShouldBe(1);
        second.Select(post => post.MessageId).ShouldBe([2]);
    }

    [Fact]
    public async Task Boundary_channel_posts_are_not_lost()
    {
        var reference = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var store = new MessageStore([
            Post(10, 1, reference - 86_400),
            Post(10, 2, reference - 2 * 86_400),
            Post(10, 3, reference - 3 * 86_400),
            Post(20, 1, reference - 2 * 86_400)
        ]);
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions
            {
                MaxActiveChannels = 1,
                MinActiveChannels = 0
            }), NullLogger<GetFeedMessagesPageQueryHandler>.Instance, NewCache());
        var first = await handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery([10, 20], null, null, null,
            0, 1, UserId: 56, SettingsKey: "boundary", AnchorOverrideSeconds: reference), CancellationToken.None);
        var second = await handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery([10, 20], null, null,
            new FeedCursor(reference - 2 * 86_400, 10, 2), 0, 10,
            UserId: 56, SettingsKey: "boundary", AnchorOverrideSeconds: reference), CancellationToken.None);

        first.Select(post => post.MessageId).ShouldBe([1]);
        second.Select(post => post.MessageId).ShouldBe([3]);
        second.Select(post => post.OwnerPeerId).ShouldBe([10L]);
        store.GroupByCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Anchor_is_bucketed()
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var anchor = now - now % 600;
        var store = new MessageStore([Post(10, 1, anchor - 1), Post(20, 1, anchor - 600 - 1)]);
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions
            {
                MinActiveChannels = 0,
                MaxActiveChannels = 10,
                AnchorBucketSeconds = 600,
                MaxActiveChannelAgeSeconds = 600
            }), NullLogger<GetFeedMessagesPageQueryHandler>.Instance, NewCache());

        var first = await handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery([10, 20], null, null, null,
            0, 10, UserId: 57), CancellationToken.None);
        var second = await handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery([10, 20], null, null, null,
            0, 10, UserId: 57), CancellationToken.None);

        first.Select(post => post.OwnerPeerId).ShouldBe([10L]);
        second.Select(post => post.OwnerPeerId).ShouldBe([10L]);
        store.GroupByCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Fresh_post_inside_current_bucket_keeps_channel_active()
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var bucket = 600;
        var bucketStart = now - now % bucket;
        var store = new MessageStore([
            Post(1, 1, bucketStart + 1),
            Post(2, 1, bucketStart - 3_600),
            Post(3, 1, bucketStart - 3_600),
            Post(4, 1, bucketStart - 3_600),
            Post(5, 1, bucketStart - 3_600)
        ]);
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions
            {
                MinActiveChannels = 1,
                MaxActiveChannelAgeSeconds = 300,
                AnchorBucketSeconds = bucket
            }), NullLogger<GetFeedMessagesPageQueryHandler>.Instance, NewCache());

        var page = await handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery([1, 2, 3, 4, 5], null, null, null,
            0, 10, UserId: 59, AnchorOverrideSeconds: bucketStart), CancellationToken.None);

        page.Select(post => post.OwnerPeerId).ShouldBe([1L]);
        store.GroupByCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Anchor_override_is_used_verbatim()
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var reference = now - 30 * 86_400;
        var store = new MessageStore([Post(10, 1, reference)]);
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions { MinActiveChannels = 0 }),
            NullLogger<GetFeedMessagesPageQueryHandler>.Instance, NewCache());

        var page = await handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery([10], null, null, null,
            0, 1, UserId: 58, AnchorOverrideSeconds: reference), CancellationToken.None);

        page.Select(post => post.MessageId).ShouldBe([1]);
        store.GroupByCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Active_set_is_cached_across_pages()
    {
        var reference = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var store = new MessageStore([Post(10, 1, reference - 10)]);
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions { MinActiveChannels = 0 }),
            NullLogger<GetFeedMessagesPageQueryHandler>.Instance, NewCache());
        var query = new GetFeedMessagesPageQuery([10], null, null, null, 0, 1,
            UserId: 55, SettingsKey: "false:");

        await handler.ExecuteQueryAsync(query, CancellationToken.None);
        await handler.ExecuteQueryAsync(query with { Max = new FeedCursor(reference - 86_400, 10, 1) },
            CancellationToken.None);
        store.GroupByCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Unsubscribed_channel_is_dropped_within_bucket()
    {
        const int anchor = 1_800_000_000;
        var store = new MessageStore([Post(10, 2, anchor), Post(20, 1, anchor - 1), Post(10, 1, anchor - 2)]);
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions { MinActiveChannels = 0 }),
            NullLogger<GetFeedMessagesPageQueryHandler>.Instance, NewCache());
        var query = new GetFeedMessagesPageQuery([10, 20], null, null, null, 0, 1,
            UserId: 55, AnchorOverrideSeconds: anchor);

        var first = await handler.ExecuteQueryAsync(query, CancellationToken.None);
        var second = await handler.ExecuteQueryAsync(query with { Channels = [10] }, CancellationToken.None);

        first.Single().MessageId.ShouldBe(2);
        second.Select(post => post.OwnerPeerId).ShouldBe([10L]);
        store.GroupByCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Newly_subscribed_channel_posts_appear_on_next_page()
    {
        const int anchor = 1_800_000_000;
        var store = new MessageStore([Post(10, 1, anchor), Post(20, 1, anchor - 1)]);
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions
            {
                MinActiveChannels = 0,
                MaxActiveChannels = 10
            }),
            NullLogger<GetFeedMessagesPageQueryHandler>.Instance, NewCache());
        var query = new GetFeedMessagesPageQuery([10], null, null, null, 0, 1,
            UserId: 55, AnchorOverrideSeconds: anchor);

        var first = await handler.ExecuteQueryAsync(query, CancellationToken.None);
        var second = await handler.ExecuteQueryAsync(query with
        {
            Channels = [10, 20],
            Offset = new FeedCursor(anchor, 10, 1),
            AnchorOverrideSeconds = anchor + 600
        }, CancellationToken.None);

        first.Single().OwnerPeerId.ShouldBe(10L);
        second.Select(post => post.OwnerPeerId).ShouldBe([20L]);
    }

    [Fact]
    public async Task Newly_subscribed_channel_rebuilds_an_empty_snapshot_intersection_in_the_same_bucket()
    {
        const int anchor = 1_800_000_000;
        var store = new MessageStore([Post(10, 1, anchor), Post(20, 1, anchor - 1)]);
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions
            {
                MinActiveChannels = 0,
                MaxActiveChannels = 10
            }),
            NullLogger<GetFeedMessagesPageQueryHandler>.Instance, NewCache());
        var query = new GetFeedMessagesPageQuery([10], null, null, null, 0, 1,
            UserId: 55, AnchorOverrideSeconds: anchor);

        var first = await handler.ExecuteQueryAsync(query, CancellationToken.None);
        var second = await handler.ExecuteQueryAsync(query with
        {
            Channels = [20],
            Offset = new FeedCursor(anchor, 10, 1)
        }, CancellationToken.None);

        first.Single().OwnerPeerId.ShouldBe(10L);
        second.Select(post => post.OwnerPeerId).ShouldBe([20L]);
        store.GroupByCalls.ShouldBe(2);
    }

    [Fact]
    public async Task Feed_channel_snapshot_cache_evicts_entries_at_its_size_limit()
    {
        using var cache = new FeedChannelSnapshotCache();
        const int channelCount = 10_000;
        const int entryCount = 201;

        for (var entryId = 0; entryId < entryCount; entryId++)
        {
            var channels = Enumerable.Range(0, channelCount)
                .Select(channelId => (long)entryId * channelCount + channelId)
                .ToArray();
            cache.Set($"snapshot:{entryId}", new FeedChannelSnapshot(channels), channelCount, TimeSpan.FromMinutes(1));
        }

        var retainedCount = 0;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            retainedCount = Enumerable.Range(0, entryCount)
                .Count(entryId => cache.TryGet($"snapshot:{entryId}", out _));
            if (retainedCount < entryCount) break;
            await Task.Delay(10);
        }

        retainedCount.ShouldBeLessThan(entryCount);
    }

    [Fact]
    public async Task Bucket_rollover_recomputes_snapshot()
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var bucket = 600;
        var firstBucket = now - now % bucket;
        var store = new MessageStore([Post(10, 1, now - 10)]);
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions
            {
                MinActiveChannels = 0,
                AnchorBucketSeconds = bucket
            }),
            NullLogger<GetFeedMessagesPageQueryHandler>.Instance, new FeedChannelSnapshotCache());
        var query = new GetFeedMessagesPageQuery([10], null, null, null, 0, 1,
            UserId: 55, SettingsKey: "rollover");

        await handler.ExecuteQueryAsync(query with { AnchorOverrideSeconds = firstBucket }, CancellationToken.None);
        await handler.ExecuteQueryAsync(query with { AnchorOverrideSeconds = firstBucket + bucket }, CancellationToken.None);

        store.GroupByCalls.ShouldBe(2);
    }

    [Fact]
    public async Task Over_limit_is_logged_once()
    {
        var reference = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var store = new MessageStore(Enumerable.Range(1, 1_500).Select(id => Post(id, 1, reference - id)).ToArray());
        var logger = new RecordingLogger<GetFeedMessagesPageQueryHandler>();
        var handler = new GetFeedMessagesPageQueryHandler(store,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions { MinActiveChannels = 0 }),
            logger, NewCache());
        var query = new GetFeedMessagesPageQuery(Enumerable.Range(1, 1_500).Select(id => (long)id).ToArray(),
            null, null, null, 0, 1, UserId: 55, SettingsKey: "false:", AnchorOverrideSeconds: reference);

        await handler.ExecuteQueryAsync(query, CancellationToken.None);
        await handler.ExecuteQueryAsync(query, CancellationToken.None);

        Assert.Equal(1, logger.WarningCount);
        Assert.Contains("total=1500", logger.WarningMessages.Single());
        Assert.Contains("kept=1000", logger.WarningMessages.Single());
        Assert.Equal(1, store.GroupByCalls);
    }

    private static MessageReadModel Post(long peerId, int messageId, int date)
    {
        var post = new MessageReadModel();
        Set(post, nameof(MessageReadModel.OwnerPeerId), peerId);
        Set(post, nameof(MessageReadModel.MessageId), messageId);
        Set(post, nameof(MessageReadModel.Date), date);
        Set(post, nameof(MessageReadModel.Post), true);
        Set(post, nameof(MessageReadModel.ToPeerType), PeerType.Channel);
        Set(post, nameof(MessageReadModel.IsQuickReplyMessage), false);
        return post;
    }

    private static FeedChannelSnapshotCache NewCache() => new();

    private static void Set<T>(T target, string name, object value)
    {
        for (var type = typeof(T); type != null; type = type.BaseType)
        {
            var property = type.GetProperty(name, System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.DeclaredOnly);
            if (property?.SetMethod != null)
            {
                property.SetValue(target, value);
                return;
            }
        }

        throw new InvalidOperationException($"Writable property '{name}' not found.");
    }

    private sealed class MessageStore(IReadOnlyCollection<MessageReadModel> posts)
        : IQueryOnlyReadModelStore<MessageReadModel>
    {
        private readonly List<MessageReadModel> _posts = posts.ToList();
        public int FindCalls { get; private set; }
        public int GroupByCalls { get; private set; }

        public void Add(MessageReadModel post) => _posts.Add(post);

        public IQueryable<MessageReadModel> GetAll() => _posts.AsQueryable();

        public Task<IReadOnlyCollection<MessageReadModel>> FindAsync(
            Expression<Func<MessageReadModel, bool>> filter, int skip = 0, int limit = 0,
            SortOptions<MessageReadModel>? sort = null, CancellationToken cancellationToken = default)
        {
            FindCalls++;
            return Task.FromResult<IReadOnlyCollection<MessageReadModel>>(
                Apply(_posts.Where(filter.Compile()), skip, limit, sort).ToArray());
        }

        public Task<IReadOnlyCollection<TResult>> FindAsync<TResult>(
            Expression<Func<MessageReadModel, bool>> filter,
            Expression<Func<MessageReadModel, TResult>> createResult, int skip = 0, int limit = 0,
            SortOptions<MessageReadModel>? sort = null, CancellationToken cancellationToken = default)
        {
            FindCalls++;
            return Task.FromResult<IReadOnlyCollection<TResult>>(
                Apply(_posts.Where(filter.Compile()), skip, limit, sort).Select(createResult.Compile()).ToArray());
        }

        public Task<MessageReadModel?> FirstOrDefaultAsync(Expression<Func<MessageReadModel, bool>> filter,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_posts.FirstOrDefault(filter.Compile()));

        public Task<TResult?> FirstOrDefaultAsync<TResult>(Expression<Func<MessageReadModel, bool>> filter,
            Expression<Func<MessageReadModel, TResult>> createResult, SortOptions<MessageReadModel>? sort = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Apply(_posts.Where(filter.Compile()), 0, 1, sort)
                .Select(createResult.Compile()).FirstOrDefault());

        public Task<long> CountAsync(Expression<Func<MessageReadModel, bool>> filter,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_posts.LongCount(filter.Compile()));

        public Task<List<TResult>> GroupByAsync<TKey, TResult>(
            Expression<Func<MessageReadModel, bool>>? filter,
            Expression<Func<MessageReadModel, TKey>> keySelector,
            Expression<Func<IGrouping<TKey, MessageReadModel>, TResult>> resultSelector)
        {
            GroupByCalls++;
            return Task.FromResult((filter == null ? _posts.AsEnumerable() : _posts.Where(filter.Compile()))
                .GroupBy(keySelector.Compile()).Select(resultSelector.Compile()).ToList());
        }

        private static IEnumerable<MessageReadModel> Apply(IEnumerable<MessageReadModel> source, int skip, int limit,
            SortOptions<MessageReadModel>? sort)
        {
            IOrderedEnumerable<MessageReadModel>? ordered = null;
            foreach (var option in sort?.GetAll() ?? [])
            {
                var selector = option.Sort.Compile();
                ordered = ordered == null
                    ? option.SortType == SortType.Ascending
                        ? source.OrderBy(selector)
                        : source.OrderByDescending(selector)
                    : option.SortType == SortType.Ascending
                        ? ordered.ThenBy(selector)
                        : ordered.ThenByDescending(selector);
            }

            var result = (IEnumerable<MessageReadModel>?)ordered ?? source;
            if (skip > 0) result = result.Skip(skip);
            if (limit > 0) result = result.Take(limit);
            return result;
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public int WarningCount { get; private set; }
        public List<string> WarningMessages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                WarningCount++;
                WarningMessages.Add(formatter(state, exception));
            }
        }
    }
}
