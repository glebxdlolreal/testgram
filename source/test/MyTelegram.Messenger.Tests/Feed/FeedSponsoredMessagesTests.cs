using EventFlow;
using EventFlow.Extensions;
using EventFlow.MongoDB.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Messenger.Handlers.LatestLayer.Feed;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Feed;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.EventFlow.MongoDB;
using MyTelegram.EventFlow.MongoDB.Extensions;
using MyTelegram.QueryHandlers.MongoDB.Messaging;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.ReadModel.MongoDB;
using MyTelegram.Schema;
using MyTelegram.Schema.Feed;
using MyTelegram.Schema.Messages;
using FeedSponsoredHandler = MyTelegram.Messenger.Handlers.LatestLayer.Feed.GetSponsoredMessagesHandler;

namespace MyTelegram.Messenger.Tests.Feed;

public sealed class FeedSponsoredMessagesTests
{
    [Fact]
    public async Task Disabled_feature_returns_empty_without_reading_campaigns()
    {
        var sponsored = new EmptyFeedSponsoredStore();
        var handler = new FeedSponsoredHandler(sponsored,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions { SponsoredEnabled = false }), Mock.Of<IUserAppService>(),
            NullLogger<FeedSponsoredHandler>.Instance);

        var response = await handler.HandleAsync(Input(42), new MyTelegram.Schema.Feed.RequestGetSponsoredMessages());

        Assert.IsType<TSponsoredMessagesEmpty>(((TRpcResult)response).Result);
        Assert.Equal(0, sponsored.GetCalls);
    }

    [RequiresMongoDbFact]
    public async Task Enabled_feature_with_no_campaigns_returns_empty()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var users = new Mock<IUserAppService>();
        users.Setup(x => x.GetAsync(42)).ReturnsAsync((IUserReadModel?)null);
        var handler = new FeedSponsoredHandler(new FeedSponsoredStore(mongo.Database, FeedOptions()),
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions { SponsoredEnabled = true }), users.Object,
            NullLogger<FeedSponsoredHandler>.Instance);

        var response = await handler.HandleAsync(Input(42), new MyTelegram.Schema.Feed.RequestGetSponsoredMessages());

        Assert.IsType<TSponsoredMessagesEmpty>(((TRpcResult)response).Result);
    }

    [RequiresMongoDbFact]
    public async Task Matching_campaign_is_returned_and_its_impression_is_counted()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var campaigns = mongo.Database.GetCollection<BsonDocument>("feed_sponsored");
        await campaigns.InsertOneAsync(new BsonDocument
        {
            ["_id"] = "campaign-1",
            ["enabled"] = true,
            ["for_you"] = true,
            ["premium_only"] = false,
            ["url"] = "https://example.org/promo",
            ["title"] = "Campaign",
            ["text"] = "A sponsored feed post",
            ["button_text"] = "Visit",
            ["impressions_limit"] = 2L
        });
        var users = new Mock<IUserAppService>();
        users.Setup(x => x.GetAsync(42)).ReturnsAsync((IUserReadModel?)null);
        var handler = new FeedSponsoredHandler(new FeedSponsoredStore(mongo.Database, FeedOptions()),
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions { SponsoredEnabled = true, SponsoredMax = 1 }), users.Object,
            NullLogger<FeedSponsoredHandler>.Instance);

        var response = await handler.HandleAsync(Input(42), new MyTelegram.Schema.Feed.RequestGetSponsoredMessages { ForYou = true });

        var message = Assert.IsType<TSponsoredMessage>(Assert.Single(
            Assert.IsType<TSponsoredMessages>(((TRpcResult)response).Result).Messages));
        Assert.Equal("Campaign", message.Title);
        Assert.Equal("A sponsored feed post", message.Message);
        Assert.Equal("Visit", message.ButtonText);
        Assert.Equal(16, message.RandomId.Length);
        var sponsoredMessages = Assert.IsType<TSponsoredMessages>(((TRpcResult)response).Result);
        Assert.Equal(5, sponsoredMessages.PostsBetween);
        Assert.Null(sponsoredMessages.FirstAfterPosts);
        Assert.Equal(1L, (await campaigns.Find(Builders<BsonDocument>.Filter.Eq("_id", "campaign-1"))
            .SingleAsync()).GetValue("impressions").ToInt64());
    }

    [RequiresMongoDbFact]
    public async Task Posts_between_can_be_overridden_and_is_clamped()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await InsertCampaignAsync(mongo.Database, "placement-campaign", premiumOnly: false);
        var users = new Mock<IUserAppService>();
        users.Setup(x => x.GetAsync(42)).ReturnsAsync((IUserReadModel?)null);
        var options = Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions
        {
            SponsoredEnabled = true,
            SponsoredPostsBetween = 72
        });
        var handler = new FeedSponsoredHandler(new FeedSponsoredStore(mongo.Database, options), options, users.Object,
            NullLogger<FeedSponsoredHandler>.Instance);

        var response = await handler.HandleAsync(Input(42), new MyTelegram.Schema.Feed.RequestGetSponsoredMessages());

        var sponsored = Assert.IsType<TSponsoredMessages>(((TRpcResult)response).Result);
        Assert.Equal(50, sponsored.PostsBetween);
        Assert.Null(sponsored.FirstAfterPosts);
        Assert.Null(sponsored.StartDelay);
        Assert.Null(sponsored.BetweenDelay);
    }

    [RequiresMongoDbFact]
    public async Task Premium_only_campaign_requires_premium()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await mongo.Database.GetCollection<BsonDocument>("feed_sponsored").InsertOneAsync(new BsonDocument
        {
            ["_id"] = "premium-campaign",
            ["enabled"] = true,
            ["for_you"] = false,
            ["premium_only"] = true,
            ["url"] = "https://example.org/promo",
            ["title"] = "Premium campaign",
            ["text"] = "Sponsored",
            ["button_text"] = "Open",
            ["impressions_limit"] = 10L
        });
        var users = new Mock<IUserAppService>();
        var user = new Mock<IUserReadModel>();
        user.SetupGet(x => x.Premium).Returns(true);
        users.Setup(x => x.GetAsync(42)).ReturnsAsync(user.Object);
        var premiumOptions = Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions
        {
            SponsoredEnabled = true
        });
        var handler = new FeedSponsoredHandler(new FeedSponsoredStore(mongo.Database, premiumOptions),
            premiumOptions, users.Object,
            NullLogger<FeedSponsoredHandler>.Instance);

        var regularStore = new FeedSponsoredStore(mongo.Database, FeedOptions());
        Assert.Empty(await regularStore.GetAsync(41, false, false, (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 1));
        var response = await handler.HandleAsync(Input(42), new MyTelegram.Schema.Feed.RequestGetSponsoredMessages());

        Assert.IsType<TSponsoredMessages>( ((TRpcResult)response).Result);
    }

    [RequiresMongoDbFact]
    public async Task Premium_sees_all_campaigns_and_regular_users_only_see_untargeted_campaigns()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var campaigns = mongo.Database.GetCollection<BsonDocument>("feed_sponsored");
        await campaigns.InsertOneAsync(new BsonDocument
        {
            ["_id"] = "no-premium-field",
            ["enabled"] = true,
            ["for_you"] = false,
            ["url"] = "https://example.org/no-field",
            ["title"] = "No premium field",
            ["text"] = "Sponsored",
            ["button_text"] = "Open",
            ["impressions_limit"] = 10L
        });
        await campaigns.InsertOneAsync(new BsonDocument
        {
            ["_id"] = "regular-campaign",
            ["enabled"] = true,
            ["for_you"] = false,
            ["premium_only"] = false,
            ["url"] = "https://example.org/regular",
            ["title"] = "Regular campaign",
            ["text"] = "Sponsored",
            ["button_text"] = "Open",
            ["impressions_limit"] = 10L
        });
        await InsertCampaignAsync(mongo.Database, "premium-target", premiumOnly: true);
        var store = new FeedSponsoredStore(mongo.Database, FeedOptions());

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var premium = await store.GetAsync(42, false, true, now, 5);
        var regular = await store.GetAsync(43, false, false, now, 5);

        Assert.Equal(3, premium.Count);
        Assert.Equal(2, regular.Count);
        Assert.DoesNotContain(regular, message => Assert.IsType<TSponsoredMessage>(message).Title == "Campaign");
        Assert.Contains(premium, message => Assert.IsType<TSponsoredMessage>(message).Title == "Campaign");
    }

    [RequiresMongoDbFact]
    public async Task Regular_user_does_not_see_targeted_campaigns()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var campaigns = mongo.Database.GetCollection<BsonDocument>("feed_sponsored");
        await InsertCampaignAsync(mongo.Database, "premium-target", premiumOnly: true);
        await campaigns.InsertOneAsync(new BsonDocument
        {
            ["_id"] = "regular-campaign",
            ["enabled"] = true,
            ["for_you"] = false,
            ["url"] = "https://example.org/regular",
            ["title"] = "Regular campaign",
            ["text"] = "Sponsored",
            ["button_text"] = "Open",
            ["impressions_limit"] = 10L
        });
        var store = new FeedSponsoredStore(mongo.Database, FeedOptions());

        var result = await store.GetAsync(42, false, false, (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 5);

        Assert.Equal(["Regular campaign"], result.Select(message => Assert.IsType<TSponsoredMessage>(message).Title));
    }

    [RequiresMongoDbFact]
    public async Task Campaigns_rotate_then_start_a_new_cycle()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await InsertCampaignAsync(mongo.Database, "campaign-1", premiumOnly: false, title: "Campaign 1");
        await InsertCampaignAsync(mongo.Database, "campaign-2", premiumOnly: false, title: "Campaign 2");
        await InsertCampaignAsync(mongo.Database, "campaign-3", premiumOnly: false, title: "Campaign 3");
        var store = new FeedSponsoredStore(mongo.Database,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions { SponsoredMaxPerHour = 10 }));
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var first = Assert.IsType<TSponsoredMessage>(Assert.Single(await store.GetAsync(42, false, false, now, 1)));
        var second = Assert.IsType<TSponsoredMessage>(Assert.Single(await store.GetAsync(42, false, false, now, 1)));
        await store.GetAsync(42, false, false, now, 1);
        var nextCycle = Assert.IsType<TSponsoredMessage>(Assert.Single(await store.GetAsync(42, false, false, now, 1)));

        Assert.Equal("Campaign 3", first.Title);
        Assert.Equal("Campaign 2", second.Title);
        Assert.Equal(first.Title, nextCycle.Title);
        Assert.Equal(2L, (await mongo.Database.GetCollection<BsonDocument>("feed_sponsored_cycles")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", "42:0:0")).SingleAsync())["cycle_id"].ToInt64());
    }

    [RequiresMongoDbFact]
    public async Task Single_campaign_is_suppressed_until_the_hourly_cap()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await InsertCampaignAsync(mongo.Database, "single-cycle-campaign", premiumOnly: false);
        var options = Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions
        {
            SponsoredCooldownSeconds = 3_600,
            SponsoredMaxPerHour = 3
        });
        var store = new FeedSponsoredStore(mongo.Database, options);
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        Assert.Single(await store.GetAsync(42, false, false, now, 1));
        Assert.Empty(await store.GetAsync(42, false, false, now + 60, 1));
        Assert.Empty(await store.GetAsync(42, false, false, now + 120, 1));
        Assert.Empty(await store.GetAsync(42, false, false, now + 180, 1));
        Assert.Equal(1L, (await mongo.Database.GetCollection<BsonDocument>("feed_sponsored")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", "single-cycle-campaign")).SingleAsync())["impressions"].ToInt64());
    }

    [RequiresMongoDbFact]
    public async Task Configured_cooldown_suppresses_repeated_request_within_one_minute()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await InsertCampaignAsync(mongo.Database, "cooldown-campaign", premiumOnly: false);
        var options = Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions
        {
            SponsoredCooldownSeconds = 3_600
        });
        var store = new FeedSponsoredStore(mongo.Database, options);
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        Assert.Single(await store.GetAsync(42, false, false, now, 1));
        Assert.Empty(await store.GetAsync(42, false, false, now + 60, 1));
        Assert.Equal(1L, (await mongo.Database.GetCollection<BsonDocument>("feed_sponsored")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", "cooldown-campaign")).SingleAsync())["impressions"].ToInt64());
    }

    [RequiresMongoDbFact]
    public async Task Hourly_cap_returns_empty()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await InsertCampaignAsync(mongo.Database, "hourly-campaign", premiumOnly: false);
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await mongo.Database.GetCollection<BsonDocument>("feed_sponsored_impressions").InsertManyAsync(
            Enumerable.Range(1, 3).Select(id => new BsonDocument
            {
                ["_id"] = $"old-{id}",
                ["user_id"] = 42L,
                ["campaign_id"] = $"old-campaign-{id}",
                ["random_id"] = new BsonBinaryData(new byte[16]),
                ["issued_at"] = now - id
            }));
        var store = new FeedSponsoredStore(mongo.Database, FeedOptions());

        Assert.Empty(await store.GetAsync(42, false, false, now, 1));
        Assert.Equal(0, (await mongo.Database.GetCollection<BsonDocument>("feed_sponsored")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", "hourly-campaign")).SingleAsync()).GetValue("impressions", 0).ToInt32());
    }

    [RequiresMongoDbFact]
    public async Task Invalid_campaign_is_dropped()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await mongo.Database.GetCollection<BsonDocument>("feed_sponsored").InsertOneAsync(new BsonDocument
        {
            ["_id"] = "invalid-campaign",
            ["enabled"] = true,
            ["for_you"] = false,
            ["url"] = "https://example.org/promo",
            ["title"] = "Campaign",
            ["text"] = "Sponsored",
            ["impressions_limit"] = 10L
        });

        Assert.Empty(await new FeedSponsoredStore(mongo.Database, FeedOptions()).GetAsync(42, false, false,
            (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 1));
    }

    [RequiresMongoDbFact]
    public async Task Ttl_index_exists()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await mongo.Database.GetCollection<BsonDocument>("feed_for_you_served").Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(new BsonDocument("updated_at", 1),
                new CreateIndexOptions { Name = "ttl_feed_for_you_served", ExpireAfter = TimeSpan.FromDays(7) }));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMongoDbContext>(new TestMongoDbContext(mongo.Database));
        services.AddReadModelMongoDbContext<TestMongoDbContext>();
        services.AddEventFlow(options =>
        {
            options.ConfigureMongoDb(mongo.Client, mongo.Database.DatabaseNamespace.DatabaseName);
            options.UseMongoDbEventStore();
            options.UseMongoDbSnapshotStore();
        });
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Feed:SponsoredImpressionTtlDays"] = "30" }).Build());
        services.AddSingleton<MongoDbIndexesCreator>();

        using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<MongoDbIndexesCreator>().CreateAllIndexesAsync();

        var indexes = await (await mongo.Database.GetCollection<BsonDocument>("feed_sponsored_impressions").Indexes.ListAsync())
            .ToListAsync();
        Assert.Contains(indexes, index => index["name"] == "idx_feed_sponsored_impressions_ttl" &&
            index.GetValue("expireAfterSeconds", 0).ToInt32() == 30 * 24 * 60 * 60);
        Assert.Contains(indexes, index => index["name"] == "idx_feed_sponsored_impressions_random_user");
        Assert.Contains(indexes, index => index["name"] == "idx_feed_sponsored_impressions_user_time");

        var servedIndexes = await (await mongo.Database.GetCollection<BsonDocument>("feed_for_you_served").Indexes.ListAsync())
            .ToListAsync();
        Assert.Contains(servedIndexes, index => index["name"] == "ttl_feed_for_you_served" &&
            index.GetValue("expireAfterSeconds", 0).ToInt32() == 30 * 24 * 60 * 60 &&
            index["key"].AsBsonDocument.GetValue("updated_at", 0).ToInt32() == 1);
        var inNewsIndexes = await (await mongo.Database.GetCollection<BsonDocument>("user_channel_news").Indexes.ListAsync())
            .ToListAsync();
        Assert.DoesNotContain(inNewsIndexes, index => index["name"] == "idx_user_channel_news_user_in_news");
        var userEnabledIndex = Assert.Single(inNewsIndexes.Where(index =>
            index["name"] == "idx_user_channel_news_user_enabled"));
        Assert.Equal(new[] { "user_id", "in_news", "channel_id" },
            userEnabledIndex["key"].AsBsonDocument.Names.ToArray());
    }

    [RequiresMongoDbFact]
    public async Task Ttl_index_is_recreated_when_days_change()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMongoDbContext>(new TestMongoDbContext(mongo.Database));
        services.AddReadModelMongoDbContext<TestMongoDbContext>();
        services.AddEventFlow(options =>
        {
            options.ConfigureMongoDb(mongo.Client, mongo.Database.DatabaseNamespace.DatabaseName);
            options.UseMongoDbEventStore();
            options.UseMongoDbSnapshotStore();
        });
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Feed:SponsoredImpressionTtlDays"] = "30" }).Build());
        services.AddSingleton<MongoDbIndexesCreator>();

        using (var provider = services.BuildServiceProvider())
        {
            await provider.GetRequiredService<MongoDbIndexesCreator>().CreateAllIndexesAsync();
        }

        var updatedServices = new ServiceCollection();
        updatedServices.AddLogging();
        updatedServices.AddSingleton<IMongoDbContext>(new TestMongoDbContext(mongo.Database));
        updatedServices.AddReadModelMongoDbContext<TestMongoDbContext>();
        updatedServices.AddEventFlow(options =>
        {
            options.ConfigureMongoDb(mongo.Client, mongo.Database.DatabaseNamespace.DatabaseName);
            options.UseMongoDbEventStore();
            options.UseMongoDbSnapshotStore();
        });
        updatedServices.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Feed:SponsoredImpressionTtlDays"] = "2" }).Build());
        updatedServices.AddSingleton<MongoDbIndexesCreator>();

        using (var provider = updatedServices.BuildServiceProvider())
        {
            await provider.GetRequiredService<MongoDbIndexesCreator>().CreateAllIndexesAsync();
        }

        var indexes = await (await mongo.Database.GetCollection<BsonDocument>("feed_sponsored_impressions")
            .Indexes.ListAsync()).ToListAsync();
        Assert.Contains(indexes, index => index["name"] == "idx_feed_sponsored_impressions_ttl" &&
            index.GetValue("expireAfterSeconds", 0).ToInt32() == 2 * 24 * 60 * 60);
    }

    [RequiresMongoDbFact]
    public async Task Report_is_recorded_only_for_an_issued_random_id()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await mongo.Database.GetCollection<BsonDocument>("feed_sponsored").InsertOneAsync(new BsonDocument
        {
            ["_id"] = "report-campaign",
            ["enabled"] = true,
            ["for_you"] = false,
            ["text"] = "Sponsored",
            ["url"] = "https://example.org/report",
            ["title"] = "Report campaign",
            ["button_text"] = "Open",
            ["impressions_limit"] = 5L
        });
        var store = new FeedSponsoredStore(mongo.Database, FeedOptions());
        var issued = Assert.IsType<TSponsoredMessage>(Assert.Single(await store.GetAsync(42, false, false,
            (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 1)));
        var reports = new Mock<ISponsoredMessagesService>(MockBehavior.Strict);
        var handler = new ReportSponsoredMessageHandler(reports.Object, Mock.Of<IUserAppService>(), store);

        var response = await handler.HandleAsync(Input(42), new RequestReportSponsoredMessage
        {
            RandomId = issued.RandomId,
            Option = "spam"u8.ToArray()
        });

        Assert.IsType<MyTelegram.Schema.Channels.TSponsoredMessageReportResultReported>(((TRpcResult)response).Result);
        Assert.True(await store.IsIssuedAsync(42, issued.RandomId, (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        Assert.False(await store.IsIssuedAsync(43, issued.RandomId, (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var impression = await mongo.Database.GetCollection<BsonDocument>("feed_sponsored_impressions")
            .Find(Builders<BsonDocument>.Filter.Eq("random_id", new BsonBinaryData(issued.RandomId.ToArray())))
            .SingleAsync();
        Assert.True(impression["reported"].AsBoolean);
        Assert.Equal(1, await mongo.Database.GetCollection<BsonDocument>("sponsored_message_events")
            .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
    }

    [RequiresMongoDbFact]
    public async Task Report_for_an_unissued_random_id_returns_ad_expired()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var reports = new Mock<ISponsoredMessagesService>();
        reports.Setup(service => service.ResolveActiveAdAsync(It.IsAny<byte[]>(), It.IsAny<int>()))
            .ReturnsAsync((SponsoredAdResolution?)null);
        var handler = new ReportSponsoredMessageHandler(reports.Object, Mock.Of<IUserAppService>(),
            new FeedSponsoredStore(mongo.Database, FeedOptions()));

        var error = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(42),
            new RequestReportSponsoredMessage { RandomId = new byte[16], Option = "spam"u8.ToArray() }));

        error.RpcError.Message.ShouldBe("AD_EXPIRED");
    }

    private static IRequestInput Input(long userId) => Mock.Of<IRequestInput>(x => x.UserId == userId);

    private static IOptions<FeedQueryOptions> FeedOptions() =>
        Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions());

    private static Task InsertCampaignAsync(IMongoDatabase database, string id, bool premiumOnly, string title = "Campaign") =>
        database.GetCollection<BsonDocument>("feed_sponsored").InsertOneAsync(new BsonDocument
        {
            ["_id"] = id,
            ["enabled"] = true,
            ["for_you"] = false,
            ["premium_only"] = premiumOnly,
            ["url"] = "https://example.org/promo",
            ["title"] = title,
            ["text"] = "Sponsored",
            ["button_text"] = "Open",
            ["impressions_limit"] = 10L
        });

    private sealed class TestMongoDbContext(IMongoDatabase database) : IMongoDbContext
    {
        public IMongoDatabase GetDatabase() => database;
    }
}
