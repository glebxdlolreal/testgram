using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using EventFlow.Queries;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Messenger.Handlers.LatestLayer.Feed;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Services.Feed;
using MyTelegram.Messenger.Services.FeedRanking;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.QueryHandlers.MongoDB.Messaging;
using MyTelegram.ReadModel.MongoDB;
using MyTelegram.Schema;
using MyTelegram.Schema.Feed;

namespace MyTelegram.Messenger.Tests.Feed;

public sealed class GetForYouHandlerTests
{
    [RequiresMongoDbFact]
    public async Task Consecutive_requests_return_disjoint_posts()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var posts = new[] { PostModel(1, 100), PostModel(2, 300), PostModel(3, 500) };
        var handler = CreateHandler(mongo.Database, () => posts);

        var first = await GetFeedAsync(handler);
        var second = await GetFeedAsync(handler);

        Assert.Empty(MessageIds(first).Intersect(MessageIds(second)));
        var scope = FeedRecommendations.ServedScope(null);
        var served = await mongo.Database.GetCollection<BsonDocument>("feed_for_you_served")
            .Find(Builders<BsonDocument>.Filter.Eq("user_id", 42L) &
                  Builders<BsonDocument>.Filter.Eq("scope", scope)).ToListAsync();
        var servedItems = served.SelectMany(row => row["served"].AsBsonArray).ToArray();
        Assert.Equal(2, servedItems.Length);
        Assert.All(servedItems, item =>
        {
            Assert.True(item.AsBsonDocument.Contains("peer_id"));
            Assert.True(item.AsBsonDocument.Contains("msg_id"));
        });
    }

    [RequiresMongoDbFact]
    public async Task Served_history_survives_subscription_change()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var channels = new List<long> { 10 };
        var posts = new[] { PostModel(1, 100), PostModel(2, 100) };
        var handler = CreateHandler(mongo.Database, () => posts, channels: channels);

        Assert.Equal(2, Assert.Single(MessageIds(await GetFeedAsync(handler))));
        channels.Add(20);
        Assert.Equal(1, Assert.Single(MessageIds(await GetFeedAsync(handler))));
        await AssertServedHistoryAsync(mongo.Database);
    }

    [RequiresMongoDbFact]
    public async Task Served_history_survives_interest_change()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var posts = new[] { PostModel(1, 100), PostModel(2, 100) };
        var handler = CreateHandler(mongo.Database, () => posts);

        Assert.Equal(2, Assert.Single(MessageIds(await GetFeedAsync(handler))));
        await mongo.Database.GetCollection<BsonDocument>("feed_user_interests").InsertOneAsync(
            new BsonDocument { ["_id"] = "42", ["category_ids"] = new BsonArray { 1 } });
        var next = await GetFeedAsync(handler);
        Assert.DoesNotContain(next.Items, item => item is TFeedItemInterestCategories);
        Assert.Equal([1], MessageIds(next));
        await AssertServedHistoryAsync(mongo.Database);
    }

    private static async Task AssertServedHistoryAsync(IMongoDatabase database)
    {
        var recommendations = new FeedRecommendations(database, Mock.Of<IIdGenerator>(), Mock.Of<IQueryProcessor>());
        var history = await recommendations.GetServedAsync(42, FeedRecommendations.ServedScope(null));
        Assert.True(history.SetEquals([(10L, 1), (10L, 2)]));
    }

    [RequiresMongoDbFact]
    public async Task Different_limits_share_served_posts()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var posts = Enumerable.Range(1, 60).Select(id => PostModel(id, 100, peerId: id + 10)).ToArray();
        var handler = CreateHandler(mongo.Database, () => posts);

        var first = await GetFeedAsync(handler, limit: 20);
        var second = await GetFeedAsync(handler, limit: 30);

        Assert.Equal(19, MessageIds(first).Length);
        Assert.Equal(29, MessageIds(second).Length);
        Assert.Empty(MessageIds(first).Intersect(MessageIds(second)));
    }

    [RequiresMongoDbFact]
    public async Task Served_history_keeps_posts_across_storage_batches()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var recommendations = new FeedRecommendations(mongo.Database, Mock.Of<IIdGenerator>(), Mock.Of<IQueryProcessor>());
        var posts = Enumerable.Range(1, 6_000)
            .Select(id => PostModel(id, 10, id))
            .ToArray();

        await recommendations.MarkServedAsync(42, "bounded", posts);
        var served = await recommendations.GetServedAsync(42, "bounded");

        Assert.Equal(6_000, served.Count);
        Assert.Contains((10L, 1), served);
        Assert.Contains((10L, 6_000), served);
        Assert.Equal(2, await mongo.Database.GetCollection<BsonDocument>("feed_for_you_served")
            .CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("user_id", 42L)));
    }

    [RequiresMongoDbFact]
    public async Task Exhausted_candidate_page_loads_older_unserved_posts()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var posts = Enumerable.Range(1, 600).Select(id => PostModel(id, 10)).ToArray();
        var pageOffsets = new List<FeedCursor?>();
        var handler = CreateHandler(mongo.Database, () => posts, maxPostsPerChannel: 100,
            onFeedQuery: query => pageOffsets.Add(query.Offset));
        var recommendations = new FeedRecommendations(mongo.Database, Mock.Of<IIdGenerator>(), Mock.Of<IQueryProcessor>());
        var servedScope = FeedRecommendations.ServedScope(null);
        await recommendations.MarkServedAsync(42, servedScope,
            posts.OrderByDescending(post => post.MessageId).Take(500).ToArray());

        var feed = await GetFeedAsync(handler, limit: 21);

        Assert.Equal(20, MessageIds(feed).Length);
        Assert.Equal(2, pageOffsets.Count);
        Assert.Null(pageOffsets[0]);
        Assert.NotNull(pageOffsets[1]);
    }

    [RequiresMongoDbFact]
    public async Task Candidate_refill_reaches_the_tail_and_restarts_after_an_empty_batch()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var posts = Enumerable.Range(1, 1_600).Select(id => PostModel(id, 10)).ToArray();
        var pageOffsets = new List<FeedCursor?>();
        var handler = CreateHandler(mongo.Database, () => posts, maxPostsPerChannel: 100,
            onFeedQuery: query => pageOffsets.Add(query.Offset));
        var recommendations = new FeedRecommendations(mongo.Database, Mock.Of<IIdGenerator>(), Mock.Of<IQueryProcessor>());
        var servedScope = FeedRecommendations.ServedScope(null);
        await recommendations.MarkServedAsync(42, servedScope,
            posts.OrderByDescending(post => post.MessageId).Take(1_500).ToArray());

        var first = await GetFeedAsync(handler, limit: 51);
        Assert.Equal(4, pageOffsets.Count);
        Assert.All(pageOffsets.Skip(1), offset => Assert.NotNull(offset));
        var second = await GetFeedAsync(handler, limit: 51);
        Assert.Equal(Enumerable.Range(1, 100).Reverse(), MessageIds(first).Concat(MessageIds(second)));

        Assert.Empty((await GetFeedAsync(handler)).Items);
        Assert.Equal(1_600, Assert.Single(MessageIds(await GetFeedAsync(handler))));
    }

    [RequiresMongoDbFact]
    public async Task Scan_limit_bounds_the_last_page_and_logs_the_page_count()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var posts = Enumerable.Range(1, 700).Select(id => PostModel(id, 10)).ToArray();
        var limits = new List<int>();
        var logger = new DebugLogger<GetForYouHandler>();
        var handler = CreateHandler(mongo.Database, () => posts, maxForYouScan: 550, logger: logger,
            onFeedQuery: query => limits.Add(query.Limit));
        var recommendations = new FeedRecommendations(mongo.Database, Mock.Of<IIdGenerator>(), Mock.Of<IQueryProcessor>());
        await recommendations.MarkServedAsync(42, FeedRecommendations.ServedScope(null), posts.Skip(150).ToArray());

        Assert.Empty((await GetFeedAsync(handler)).Items);
        Assert.Equal([500, 50], limits);
        Assert.Contains(logger.Messages, message => message.Contains("posts=550, pages=2", StringComparison.Ordinal));
        Assert.Equal(700, Assert.Single(MessageIds(await GetFeedAsync(handler))));
    }

    private sealed class DebugLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level == LogLevel.Debug;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
            Func<TState, Exception?, string> format)
        {
            if (IsEnabled(level)) Messages.Add(format(state, error));
        }
    }

    [RequiresMongoDbFact]
    public async Task Refresh_restarts_when_everything_served()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var posts = new[] { PostModel(1, 100), PostModel(2, 100), PostModel(3, 100) };
        var handler = CreateHandler(mongo.Database, () => posts);

        var first = await GetFeedAsync(handler, refresh: true);
        var second = await GetFeedAsync(handler, refresh: true);
        var third = await GetFeedAsync(handler, refresh: true);
        var restarted = await GetFeedAsync(handler, refresh: true);

        Assert.Empty(MessageIds(first).Intersect(MessageIds(second)));
        Assert.Empty(MessageIds(second).Intersect(MessageIds(third)));
        Assert.Equal([3], MessageIds(first));
        Assert.Equal([2], MessageIds(second));
        Assert.Equal([1], MessageIds(third));
        Assert.Equal(MessageIds(first), MessageIds(restarted));
    }

    [RequiresMongoDbFact]
    public async Task Refresh_returns_fresh_unserved_posts()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var posts = new List<IMessageReadModel> { PostModel(1, 100, now - 20_000), PostModel(2, 100, now - 10_000) };
        var handler = CreateHandler(mongo.Database, () => posts);

        Assert.Equal(2, Assert.Single(MessageIds(await GetFeedAsync(handler))));
        posts.Add(PostModel(3, 100, now - 60));

        Assert.Equal(3, Assert.Single(MessageIds(await GetFeedAsync(handler, refresh: true))));
        Assert.Equal(1, Assert.Single(MessageIds(await GetFeedAsync(handler, refresh: true))));
    }

    [RequiresMongoDbFact]
    public async Task Refresh_after_subscription_still_returns_new_posts()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var channels = new List<long> { 10 };
        var posts = new List<IMessageReadModel> { PostModel(1, 100) };
        var handler = CreateHandler(mongo.Database, () => posts, channels: channels);

        Assert.Equal(1, Assert.Single(MessageIds(await GetFeedAsync(handler))));
        channels.Add(20);
        posts.Add(PostModel(2, 100, (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 30, peerId: 20));

        Assert.Equal(2, Assert.Single(MessageIds(await GetFeedAsync(handler, refresh: true, limit: 3))));
    }

    [RequiresMongoDbFact]
    public async Task Search_requests_keep_the_existing_repeat_behavior()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var posts = new[] { PostModel(1, 100) };
        var handler = CreateHandler(mongo.Database, () => posts);

        var first = await GetFeedAsync(handler, query: "needle");
        var second = await GetFeedAsync(handler, query: "needle");

        Assert.Equal([1], MessageIds(first));
        Assert.Equal([1], MessageIds(second));
        Assert.Equal(first.RecommendationId, second.RecommendationId);
    }

    [Fact]
    public void Missing_converted_message_skips_only_its_group()
    {
        var selected = new[] { Post(10, 1), Post(10, 2), Post(20, 3) };
        var converted = new IMessage[]
        {
            Message(10, 1),
            Message(20, 3)
        };

        var items = GetForYouHandler.BuildMessageItems(selected, converted);

        var item = Assert.Single(items);
        Assert.Equal(3, Assert.IsType<TFeedItemMessage>(item).Message.Id);
    }

    private static GetForYouHandler CreateHandler(IMongoDatabase database,
        Func<IReadOnlyCollection<IMessageReadModel>> loadPosts, int maxPostsPerChannel = 2,
        Action<GetFeedMessagesPageQuery>? onFeedQuery = null, IReadOnlyCollection<long>? channels = null,
        int maxForYouScan = 10_000, ILogger<GetForYouHandler>? logger = null)
    {
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(query => query.ProcessAsync(It.IsAny<GetFeedMessagesPageQuery>(), It.IsAny<CancellationToken>()))
            .Returns((GetFeedMessagesPageQuery request, CancellationToken _) =>
            {
                onFeedQuery?.Invoke(request);
                IEnumerable<IMessageReadModel> ordered = loadPosts()
                    .OrderByDescending(message => message.Date)
                    .ThenByDescending(message => message.OwnerPeerId)
                    .ThenByDescending(message => message.MessageId);
                if (request.Offset is { } offset)
                {
                    ordered = ordered.Where(message => message.Date < offset.Date ||
                        message.Date == offset.Date && (message.OwnerPeerId < offset.PeerId ||
                            message.OwnerPeerId == offset.PeerId && message.MessageId < offset.MessageId))
                        .OrderByDescending(message => message.Date)
                        .ThenByDescending(message => message.OwnerPeerId)
                        .ThenByDescending(message => message.MessageId);
                }

                return Task.FromResult<IReadOnlyCollection<IMessageReadModel>>(
                    ordered.Skip(Math.Max(0, request.AddOffset)).Take(request.Limit).ToArray());
            });
        queries.Setup(query => query.ProcessAsync(It.IsAny<GetMessagesQuery>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(loadPosts()));
        queries.Setup(query => query.ProcessAsync(It.IsAny<GetMessagesByIdListQuery>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(loadPosts()));
        queries.Setup(query => query.ProcessAsync(It.IsAny<GetChannelByChannelIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IChannelReadModel>());

        var messageConverter = new Mock<IMessageConverterService>();
        messageConverter.Setup(converter => converter.ToMessageList(It.IsAny<long>(),
                It.IsAny<IReadOnlyCollection<IMessageReadModel>>(), It.IsAny<IReadOnlyCollection<IPollReadModel>?>(),
                It.IsAny<IReadOnlyCollection<IPollAnswerVoterReadModel>?>(), It.IsAny<IReadOnlyCollection<IUserReactionReadModel>?>()))
            .Returns((long _, IReadOnlyCollection<IMessageReadModel> models, IReadOnlyCollection<IPollReadModel>? _,
                IReadOnlyCollection<IPollAnswerVoterReadModel>? _, IReadOnlyCollection<IUserReactionReadModel>? _) =>
                models.Select(model => (IMessage)new TMessage
                {
                    Id = model.MessageId,
                    PeerId = new TPeerChannel { ChannelId = model.OwnerPeerId }
                }).ToList());

        var chatConverter = new Mock<IChatConverterService>();
        chatConverter.Setup(converter => converter.GetChannelListAsync(It.IsAny<IRequestWithAccessHashKeyId>(),
                It.IsAny<List<long>>(), It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>?>()))
            .ReturnsAsync([]);
        var sources = new Mock<IFeedSources>();
        sources.Setup(service => service.ResolveAsync(42, 0, null, true))
            .ReturnsAsync(() => (new TFeedSettings { FilterIds = [] }, channels ?? [10]));

        var ids = new Mock<IIdGenerator>();
        long recommendationId = 100;
        ids.Setup(generator => generator.NextLongIdAsync(IdType.FeedRecommendationId,
                It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(Interlocked.Increment(ref recommendationId)));
        var recommendations = new FeedRecommendations(database, ids.Object, queries.Object);
        return new GetForYouHandler(queries.Object, chatConverter.Object, messageConverter.Object, database,
            Microsoft.Extensions.Options.Options.Create(new FeedRankingOptions
            {
                MinTextLength = 1,
                MaxPostsPerChannelPerPage = maxPostsPerChannel
            }),
            sources.Object, recommendations,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions { MaxForYouScan = maxForYouScan }),
            logger ?? NullLogger<GetForYouHandler>.Instance);
    }

    private static async Task<TForYouFeed> GetFeedAsync(GetForYouHandler handler,
        bool refresh = false, string? query = null, int limit = 2)
    {
        var response = await handler.HandleAsync(Mock.Of<IRequestInput>(input => input.UserId == 42),
            new RequestGetForYou { Limit = limit, Refresh = refresh, Query = query });
        return Assert.IsType<TForYouFeed>(((TRpcResult)response).Result);
    }

    private static int[] MessageIds(TForYouFeed feed) => feed.Items
        .OfType<TFeedItemMessage>()
        .Select(item => Assert.IsType<TMessage>(item.Message).Id)
        .ToArray();

    private static IMessageReadModel PostModel(int messageId, int textLength, int? date = null, long peerId = 10)
    {
        var post = new Mock<IMessageReadModel>();
        post.SetupGet(model => model.OwnerPeerId).Returns(peerId);
        post.SetupGet(model => model.MessageId).Returns(messageId);
        post.SetupGet(model => model.Date).Returns(date ?? (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 10_000);
        post.SetupGet(model => model.Message).Returns(new string('x', textLength) + messageId);
        post.SetupGet(model => model.Post).Returns(true);
        post.SetupGet(model => model.ToPeerType).Returns(PeerType.Channel);
        post.SetupGet(model => model.MessageType).Returns(MessageType.Text);
        return post.Object;
    }

    private static IMessageReadModel Post(long peerId, int messageId)
    {
        var post = new MessageReadModel();
        Set(post, nameof(MessageReadModel.OwnerPeerId), peerId);
        Set(post, nameof(MessageReadModel.MessageId), messageId);
        Set(post, nameof(MessageReadModel.GroupedId), peerId == 10 ? 100L : null);
        return post;
    }

    private static TMessage Message(long peerId, int messageId) => new()
    {
        Id = messageId,
        PeerId = new TPeerChannel { ChannelId = peerId }
    };

    private static void Set<T>(T target, string name, object? value)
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
}
