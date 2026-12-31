using System.Text.Json.Nodes;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Channel;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers;
using MyTelegram.Messenger.Handlers.LatestLayer.Account;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Business;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.StarsSubscriptions;
using MyTelegram.Messenger.Services.Stats;
using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Account;
using MyTelegram.Schema.Extensions;
using MyTelegram.Schema.Messages;
using MyTelegram.Schema.Payments;
using MyTelegram.Services.Services;
using MyTelegram.Services.TLObjectConverters;

namespace MyTelegram.Messenger.Tests.Payments;

/// <summary>
/// End-to-end unit and MongoDB integration tests for the Telegram Revenue API
/// (<see href="https://corefork.telegram.org/api/revenue"/>), covering:
/// <list type="bullet">
/// <item>Currency chart formatting (<c>TON</c>/<c>XTR</c>, stacked bars, hourly ad impressions)</item>
/// <item>Broadcast channel, bot, self, megagroup and monoforum revenue stats and capabilities</item>
/// <item>Sponsored message views -> 50% TON ad revenue share, hourly aggregation, impressions and realtime pushes</item>
/// <item>2FA preflight, freshness checks, SRP ID validation, TDLib amount=0 and withdrawal URL handling</item>
/// <item>Transaction TL serialization, paired-flag guards, and BSON numeric safety</item>
/// <item>Ads account URL, business rights, bot policy, and <c>account.getPaidMessagesRevenue</c></item>
/// </list>
/// </summary>
public class RevenueApiTests
{
    private const long OwnerId = 2_080_001;
    private const long AdminId = 2_080_002;
    private const long ViewerId = 2_080_003;
    private const long Viewer2Id = 2_080_004;
    private const long BotId = MyTelegramConsts.BotUserInitId + 801;
    private const long BroadcastId = 800_000_800_001;
    private const long MegagroupId = 800_000_800_002;
    private const long MonoforumId = 800_000_800_003;
    private const long DeletedChannelId = 800_000_800_004;

    private static IRequestInput Input(long userId = OwnerId, long permAuthKeyId = 9_999)
    {
        var input = new Mock<IRequestInput>(MockBehavior.Loose);
        input.SetupGet(x => x.UserId).Returns(userId);
        input.SetupGet(x => x.PermAuthKeyId).Returns(permAuthKeyId);
        input.SetupGet(x => x.Layer).Returns(222);
        return input.Object;
    }

    private static IOptionsMonitor<MyTelegramMessengerServerOptions> OptionsMonitor(
        Action<MyTelegramMessengerServerOptions>? configure = null)
    {
        var opts = new MyTelegramMessengerServerOptions();
        configure?.Invoke(opts);
        var monitor = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>(MockBehavior.Loose);
        monitor.SetupGet(x => x.CurrentValue).Returns(opts);
        return monitor.Object;
    }

    private static IObject Unwrap(IObject result) => result is TRpcResult rpc ? rpc.Result : result;

    private static IChannelReadModel MockChannel(
        long channelId,
        bool broadcast = true,
        bool isMonoforum = false,
        bool isDeleted = false,
        bool restrictedSponsored = false,
        long creatorId = OwnerId,
        long[]? adminIds = null)
    {
        var mock = new Mock<IChannelReadModel>(MockBehavior.Loose);
        mock.SetupGet(c => c.ChannelId).Returns(channelId);
        mock.SetupGet(c => c.Broadcast).Returns(broadcast);
        mock.SetupGet(c => c.MegaGroup).Returns(!broadcast && !isMonoforum);
        mock.SetupGet(c => c.IsMonoforum).Returns(isMonoforum);
        mock.SetupGet(c => c.IsDeleted).Returns(isDeleted);
        mock.SetupGet(c => c.RestrictedSponsored).Returns(restrictedSponsored);
        mock.SetupGet(c => c.CreatorId).Returns(creatorId);
        var admins = (adminIds ?? []).Select(id => new ChatAdmin(creatorId, true, id, new ChatAdminRights(), null)).ToList();
        mock.SetupGet(c => c.AdminList).Returns(admins);
        return mock.Object;
    }

    private static IUserReadModel MockUser(long userId, bool bot = false, bool isDeleted = false)
    {
        var mock = new Mock<IUserReadModel>(MockBehavior.Loose);
        mock.SetupGet(u => u.UserId).Returns(userId);
        mock.SetupGet(u => u.Bot).Returns(bot);
        mock.SetupGet(u => u.IsDeleted).Returns(isDeleted);
        return mock.Object;
    }

    private static Mock<IQueryProcessor> Queries(
        IDictionary<long, IChannelReadModel>? channels = null,
        IDictionary<long, IUserReadModel>? users = null,
        int? deviceDateCreated = null)
    {
        var channelMap = channels ?? new Dictionary<long, IChannelReadModel>
        {
            [BroadcastId] = MockChannel(BroadcastId, broadcast: true, adminIds: [AdminId]),
            [MegagroupId] = MockChannel(MegagroupId, broadcast: false, adminIds: [AdminId]),
            [MonoforumId] = MockChannel(MonoforumId, broadcast: false, isMonoforum: true, adminIds: [AdminId]),
            [DeletedChannelId] = MockChannel(DeletedChannelId, broadcast: true, isDeleted: true),
        };
        var userMap = users ?? new Dictionary<long, IUserReadModel>
        {
            [OwnerId] = MockUser(OwnerId),
            [AdminId] = MockUser(AdminId),
            [ViewerId] = MockUser(ViewerId),
            [BotId] = MockUser(BotId, bot: true),
        };

        var queries = new Mock<IQueryProcessor>(MockBehavior.Loose);
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetChannelByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GetChannelByIdQuery q, CancellationToken _) =>
                channelMap.TryGetValue(q.ChannelId, out var ch) ? ch : null);
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetUserByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GetUserByIdQuery q, CancellationToken _) =>
                userMap.TryGetValue(q.UserId, out var u) ? u : null);

        if (deviceDateCreated.HasValue)
        {
            var device = new Mock<IDeviceReadModel>(MockBehavior.Loose);
            device.SetupGet(d => d.DateCreated).Returns(deviceDateCreated.Value);
            queries.Setup(q => q.ProcessAsync(It.IsAny<GetDeviceByAuthKeyIdQuery>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(device.Object);
        }

        return queries;
    }

    private static async Task SeedBotOwnerAsync(IMongoDatabase db, long botId = BotId, long ownerId = OwnerId)
    {
        await db.GetCollection<BsonDocument>("bot-owners").InsertOneAsync(new BsonDocument
        {
            ["BotId"] = botId,
            ["OwnerId"] = ownerId,
        });
    }

    // =========================================================================
    // 1. RevenueGraphHelper & GraphBuilder formatting
    // =========================================================================

    [Fact]
    public async Task Daily_revenue_graph_emits_TON_and_XTR_currency_formatters_and_stacked_bars()
    {
        const int now = 1_760_000_000;
        var day = now - now % 86_400;
        var totals = new Dictionary<long, long> { [day] = 5_000_000_000L };

        var tonSpec = RevenueGraphHelper.BuildDailyRevenueSpec(totals, now, isTon: true);
        tonSpec.Kind.ShouldBe(GraphKind.StackedBar);
        tonSpec.Series[0].ColorKey.ShouldBe("primary");
        tonSpec.YTickFormatter.ShouldNotBeNull();
        tonSpec.YTickFormatter!.ShouldContain("TON");
        tonSpec.YTooltipFormatter.ShouldNotBeNull();
        tonSpec.YTooltipFormatter!.ShouldContain("TON");

        var tonGraph = (await new GraphBuilder(new FakeAsyncGraphStore())
                .BuildInlineAsync(tonSpec, dark: false, snapshotId: "ton-test", nowUnix: now))
            .ShouldBeOfType<TStatsGraph>();
        var tonJson = JsonNode.Parse(tonGraph.Json.ShouldBeOfType<TDataJSON>().Data)!.AsObject();
        tonJson["stacked"]!.GetValue<bool>().ShouldBeTrue();
        tonJson["types"]!.AsObject()["y0"]!.GetValue<string>().ShouldBe("bar");
        tonJson["yTickFormatter"]!.GetValue<string>().ShouldContain("TON");
        tonJson["yTooltipFormatter"]!.GetValue<string>().ShouldContain("TON");

        var xtrSpec = RevenueGraphHelper.BuildDailyRevenueSpec(new Dictionary<long, long> { [day] = 500L }, now, isTon: false);
        xtrSpec.Kind.ShouldBe(GraphKind.StackedBar);
        xtrSpec.Series[0].ColorKey.ShouldBe("golden");
        xtrSpec.YTickFormatter!.ShouldContain("XTR");
        xtrSpec.YTooltipFormatter!.ShouldContain("XTR");

        var xtrGraph = (await new GraphBuilder(new FakeAsyncGraphStore())
                .BuildInlineAsync(xtrSpec, dark: false, snapshotId: "xtr-test", nowUnix: now))
            .ShouldBeOfType<TStatsGraph>();
        var xtrJson = JsonNode.Parse(xtrGraph.Json.ShouldBeOfType<TDataJSON>().Data)!.AsObject();
        xtrJson["stacked"]!.GetValue<bool>().ShouldBeTrue();
        xtrJson["types"]!.AsObject()["y0"]!.GetValue<string>().ShouldBe("bar");
        xtrJson["yTickFormatter"]!.GetValue<string>().ShouldContain("XTR");
        xtrJson["yTooltipFormatter"]!.GetValue<string>().ShouldContain("XTR");
    }

    [Fact]
    public async Task Ad_impressions_top_hours_graph_uses_hours_0_to_23_y0_bar_and_no_subchart()
    {
        const int now = 1_760_000_000;
        var hours = new Dictionary<int, long> { [0] = 3, [14] = 17, [23] = 5 };

        var spec = RevenueGraphHelper.BuildAdImpressionsTopHoursSpec(hours);
        spec.Kind.ShouldBe(GraphKind.Bar);
        spec.ShowSubchart.ShouldBeFalse();
        spec.XAxisMillis.Count.ShouldBe(24);
        spec.XAxisMillis[0].ShouldBe(0);
        spec.XAxisMillis[23].ShouldBe(23);
        spec.Series.Count.ShouldBe(1);
        spec.Series[0].Id.ShouldBe("y0");
        spec.Series[0].Values[14].ShouldBe(17);

        var graph = (await new GraphBuilder(new FakeAsyncGraphStore())
                .BuildInlineAsync(spec, dark: false, snapshotId: "impressions-test", nowUnix: now))
            .ShouldBeOfType<TStatsGraph>();
        var root = JsonNode.Parse(graph.Json.ShouldBeOfType<TDataJSON>().Data)!.AsObject();
        root["subchart"]!.AsObject()["show"]!.GetValue<bool>().ShouldBeFalse();
        root["types"]!.AsObject()["y0"]!.GetValue<string>().ShouldBe("bar");
        root["xTickFormatter"]!.GetValue<string>().ShouldBe("statsFormat('hour')");
        root["xTooltipFormatter"]!.GetValue<string>().ShouldBe("statsTooltipFormat('hour')");
        root["columns"]!.AsArray()[0]!.AsArray().Count.ShouldBe(25);
    }

    [Fact]
    public async Task Empty_ad_impressions_graph_returns_statsGraphError()
    {
        var spec = RevenueGraphHelper.BuildAdImpressionsTopHoursSpec(new Dictionary<int, long>());
        var graph = await new GraphBuilder(new FakeAsyncGraphStore())
            .BuildInlineAsync(spec, dark: false, snapshotId: "impressions-empty", nowUnix: 1_760_000_000);
        graph.ShouldBeOfType<TStatsGraphError>();
    }

    // =========================================================================
    // 2. GetStarsRevenueStatsHandler (Channel, Bot, Self, Megagroup, Monoforum)
    // =========================================================================

    [RequiresMongoDbFact]
    public async Task Channel_ton_revenue_stats_include_top_hours_graph_revenue_graph_and_ton_rate()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var metricsStore = new MetricsStore(mongo.Database);
        var nowUnix = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var utcDay = nowUnix - nowUnix % 86_400;

        await ChannelRevenueHelper.CreditAdProceedsAsync(mongo.Database, BroadcastId, 2_500_000_000L, nowUnix);
        await metricsStore.RecordAsync(
            new StatsEntityKey(StatsEntityType.Channel, BroadcastId, 0),
            StatsMetricNames.AdImpressionsByHour,
            utcDay,
            4,
            new Dictionary<string, long> { ["9"] = 4 });

        var handler = new GetStarsRevenueStatsHandler(
            mongo.Database,
            new PeerHelper(),
            Queries().Object,
            new GraphBuilder(new FakeAsyncGraphStore()),
            OptionsMonitor(),
            metricsStore);

        var stats = Unwrap(await handler.HandleAsync(Input(), new RequestGetStarsRevenueStats
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastId },
            Ton = true,
        })).ShouldBeOfType<TStarsRevenueStats>();

        stats.TopHoursGraph.ShouldBeOfType<TStatsGraph>();
        stats.RevenueGraph.ShouldBeOfType<TStatsGraph>();
        stats.UsdRate.ShouldBe(new RatesConfig().TonUsdRate);

        var status = stats.Status.ShouldBeOfType<TStarsRevenueStatus>();
        status.CurrentBalance.ShouldBeOfType<TStarsTonAmount>().Amount.ShouldBe(2_500_000_000L);
        status.AvailableBalance.ShouldBeOfType<TStarsTonAmount>().Amount.ShouldBe(2_500_000_000L);
        status.OverallRevenue.ShouldBeOfType<TStarsTonAmount>().Amount.ShouldBe(2_500_000_000L);
        status.WithdrawalEnabled.ShouldBeFalse();
    }

    [RequiresMongoDbFact]
    public async Task Bot_ton_revenue_stats_read_ton_ledger_preserve_overall_after_spend_and_populate_top_hours()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await SeedBotOwnerAsync(mongo.Database);
        var metricsStore = new MetricsStore(mongo.Database);
        var nowUnix = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var utcDay = nowUnix - nowUnix % 86_400;

        await TonBalanceHelper.CreditAdProceedsAsync(mongo.Database, BotId, 3_000_000_000L, nowUnix);
        // Simulate spending / withdrawal reducing current balance to 1 TON while overall remains 3 TON.
        await TonBalanceHelper.AddBalanceAsync(mongo.Database, BotId, -2_000_000_000L);
        await TonBalanceHelper.AddTransactionAsync(mongo.Database, BotId, -2_000_000_000L,
            peerKind: StarsTransactionPeerKind.Fragment);

        await metricsStore.RecordAsync(
            new StatsEntityKey(StatsEntityType.Bot, BotId, 0),
            StatsMetricNames.AdImpressionsByHour,
            utcDay,
            7,
            new Dictionary<string, long> { ["15"] = 7 });

        var handler = new GetStarsRevenueStatsHandler(
            mongo.Database,
            new PeerHelper(),
            Queries().Object,
            new GraphBuilder(new FakeAsyncGraphStore()),
            OptionsMonitor(o => o.Stars.WithdrawalUrl = "https://fragment.example/withdraw/{peer_id}/{currency}/{amount}"),
            metricsStore);

        var stats = Unwrap(await handler.HandleAsync(Input(), new RequestGetStarsRevenueStats
        {
            Peer = new TInputPeerUser { UserId = BotId },
            Ton = true,
        })).ShouldBeOfType<TStarsRevenueStats>();

        stats.TopHoursGraph.ShouldBeOfType<TStatsGraph>();
        stats.RevenueGraph.ShouldBeOfType<TStatsGraph>();
        var status = stats.Status.ShouldBeOfType<TStarsRevenueStatus>();
        status.CurrentBalance.ShouldBeOfType<TStarsTonAmount>().Amount.ShouldBe(1_000_000_000L);
        status.AvailableBalance.ShouldBeOfType<TStarsTonAmount>().Amount.ShouldBe(1_000_000_000L);
        status.OverallRevenue.ShouldBeOfType<TStarsTonAmount>().Amount.ShouldBe(3_000_000_000L);
        status.WithdrawalEnabled.ShouldBeTrue();
    }

    [RequiresMongoDbFact]
    public async Task Self_ton_revenue_stats_read_ton_ledger_with_null_top_hours_and_stars_rate_is_0_013()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var nowUnix = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await TonBalanceHelper.AddBalanceAsync(mongo.Database, OwnerId, 1_500_000_000L);
        await TonBalanceHelper.AddTransactionAsync(mongo.Database, OwnerId, 1_500_000_000L, title: "Gift resale");

        var handler = new GetStarsRevenueStatsHandler(
            mongo.Database,
            new PeerHelper(),
            Queries().Object,
            new GraphBuilder(new FakeAsyncGraphStore()),
            OptionsMonitor());

        var tonStats = Unwrap(await handler.HandleAsync(Input(), new RequestGetStarsRevenueStats
        {
            Peer = new TInputPeerSelf(),
            Ton = true,
        })).ShouldBeOfType<TStarsRevenueStats>();
        tonStats.TopHoursGraph.ShouldBeNull();
        tonStats.RevenueGraph.ShouldBeOfType<TStatsGraph>();
        tonStats.Status.ShouldBeOfType<TStarsRevenueStatus>().CurrentBalance.ShouldBeOfType<TStarsTonAmount>().Amount.ShouldBe(1_500_000_000L);

        var starsStats = Unwrap(await handler.HandleAsync(Input(), new RequestGetStarsRevenueStats
        {
            Peer = new TInputPeerSelf(),
            Ton = false,
        })).ShouldBeOfType<TStarsRevenueStats>();
        starsStats.TopHoursGraph.ShouldBeNull();
        starsStats.UsdRate.ShouldBe(0.013);
    }

    [RequiresMongoDbFact]
    public async Task Megagroup_rejects_ton_revenue_stats_but_allows_stars_and_monoforum_or_deleted_fails()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var handler = new GetStarsRevenueStatsHandler(
            mongo.Database,
            new PeerHelper(),
            Queries().Object,
            new GraphBuilder(new FakeAsyncGraphStore()),
            OptionsMonitor());

        var tonEx = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(), new RequestGetStarsRevenueStats
        {
            Peer = new TInputPeerChannel { ChannelId = MegagroupId },
            Ton = true,
        }));
        tonEx.Message.ShouldContain("CHANNEL_INVALID");

        var starsStats = Unwrap(await handler.HandleAsync(Input(), new RequestGetStarsRevenueStats
        {
            Peer = new TInputPeerChannel { ChannelId = MegagroupId },
            Ton = false,
        })).ShouldBeOfType<TStarsRevenueStats>();
        starsStats.TopHoursGraph.ShouldBeNull();

        foreach (var badChannelId in new[] { MonoforumId, DeletedChannelId })
        {
            var ex = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(), new RequestGetStarsRevenueStats
            {
                Peer = new TInputPeerChannel { ChannelId = badChannelId },
                Ton = false,
            }));
            ex.Message.ShouldContain("CHANNEL_INVALID");
        }
    }

    // =========================================================================
    // 3. Sponsored Ads -> 50% TON Revenue, Hourly Aggregation & Realtime Pushes
    // =========================================================================

    [Fact]
    public void Owner_share_per_view_is_50_percent_of_cpm_per_1000_views()
    {
        SponsoredMessagesService.CalculateOwnerSharePerViewNanos(0, null).ShouldBe(0);
        SponsoredMessagesService.CalculateOwnerSharePerViewNanos(-100, null).ShouldBe(0);
        SponsoredMessagesService.CalculateOwnerSharePerViewNanos(2_000_000_000L, null).ShouldBe(1_000_000L);
        SponsoredMessagesService.CalculateOwnerSharePerViewNanos(500L, null).ShouldBe(1L);
        SponsoredMessagesService.CalculateOwnerSharePerViewNanos(2_000_000_000L, 42L).ShouldBe(42L);
    }

    [RequiresMongoDbFact]
    public async Task Sponsored_channel_views_credit_50_percent_ton_merge_same_hour_dedup_repeat_and_push_to_admins()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var sponsored = new SponsoredMessagesService(mongo.Database);
        var metricsStore = new MetricsStore(mongo.Database);
        var pushedPeers = new List<(long UserId, IObject Data)>();
        var sender = new Mock<IObjectMessageSender>(MockBehavior.Loose);
        sender.Setup(s => s.PushMessageToPeerAsync(It.IsAny<Peer>(), It.IsAny<TUpdates>(), It.IsAny<long?>(),
                It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int?>(),
                It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()))
            .Callback<Peer, TUpdates, long?, long?, long?, long?, int, int?, long, PushData?, List<long>?>((peer, data, _, _, _, _, _, _, _, _, _) =>
                pushedPeers.Add((peer.PeerId, data)))
            .Returns(Task.CompletedTask);

        var channelApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        channelApp.Setup(c => c.GetAsync((long?)BroadcastId))
            .ReturnsAsync(MockChannel(BroadcastId, broadcast: true, adminIds: [AdminId]));
        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);

        var adRevenue = new SponsoredAdRevenueService(
            sponsored, metricsStore, mongo.Database, channelApp.Object, userApp.Object, sender.Object, OptionsMonitor());
        var viewHandler = new ViewSponsoredMessageHandler(sponsored, adRevenue);

        var randomId = new byte[] { 10, 20, 30, 40 };
        await mongo.Database.GetCollection<SponsoredMessageDocument>("sponsored_messages").InsertOneAsync(
            new SponsoredMessageDocument
            {
                PeerType = (int)PeerType.Channel,
                PeerId = BroadcastId,
                RandomId = randomId,
                Title = "Sponsor",
                Message = "Buy something",
                Url = "https://example.com",
                CpmNanos = 2_000_000_000L, // 2 TON CPM => 1_000_000 nanos/view owner share
                Active = true,
            });

        // First unique viewer -> credits 1_000_000 nanos, records impression, pushes to creator + admin.
        Unwrap(await viewHandler.HandleAsync(Input(ViewerId), new RequestViewSponsoredMessage { RandomId = randomId }))
            .ShouldBeOfType<TBoolTrue>();

        // Same viewer repeats -> deduplicated, no extra credit or impression.
        Unwrap(await viewHandler.HandleAsync(Input(ViewerId), new RequestViewSponsoredMessage { RandomId = randomId }))
            .ShouldBeOfType<TBoolTrue>();

        // Second unique viewer in the same hour -> merges into the same hourly bucket (total 2_000_000 nanos).
        Unwrap(await viewHandler.HandleAsync(Input(Viewer2Id), new RequestViewSponsoredMessage { RandomId = randomId }))
            .ShouldBeOfType<TBoolTrue>();

        var (current, overall) = await ChannelRevenueHelper.GetBalanceAsync(
            mongo.Database, BroadcastId, ChannelRevenueHelper.TonCurrency);
        current.ShouldBe(2_000_000L);
        overall.ShouldBe(2_000_000L);

        var txDocs = await mongo.Database.GetCollection<ChannelRevenueTransactionDocument>(
                ChannelRevenueHelper.TransactionCollection)
            .Find(x => x.PeerId == BroadcastId && x.Currency == ChannelRevenueHelper.TonCurrency)
            .ToListAsync();
        txDocs.Count.ShouldBe(1);
        txDocs[0].Amount.ShouldBe(2_000_000L);
        txDocs[0].PeerKind.ShouldBe(StarsTransactionPeerKind.Ads);
        txDocs[0].Title.ShouldBeNull();
        txDocs[0].Description.ShouldBeNull();
        txDocs[0].AdsProceedsFromDate.ShouldNotBeNull();
        txDocs[0].AdsProceedsToDate.ShouldNotBeNull();
        (txDocs[0].AdsProceedsToDate!.Value - txDocs[0].AdsProceedsFromDate!.Value).ShouldBe(ChannelRevenueHelper.AdProceedsBucketSeconds);

        var tlTx = ChannelRevenueHelper.ToTl(txDocs[0]);
        tlTx.Peer.ShouldBeOfType<TStarsTransactionPeerAds>();
        tlTx.Title.ShouldBeNull();
        tlTx.Description.ShouldBeNull();
        tlTx.AdsProceedsFromDate.ShouldBe(txDocs[0].AdsProceedsFromDate);
        tlTx.AdsProceedsToDate.ShouldBe(txDocs[0].AdsProceedsToDate);
        Should.NotThrow(() => tlTx.ToBytes());

        // Realtime updateStarsRevenueStatus pushed to BOTH creator and admin on each unique view.
        pushedPeers.Count(p => p.UserId == OwnerId).ShouldBe(2);
        pushedPeers.Count(p => p.UserId == AdminId).ShouldBe(2);
        var lastUpdate = pushedPeers[^1].Data.ShouldBeOfType<TUpdates>()
            .Updates.Single().ShouldBeOfType<TUpdateStarsRevenueStatus>();
        lastUpdate.Peer.ShouldBeOfType<TPeerChannel>().ChannelId.ShouldBe(BroadcastId);
        lastUpdate.Status.ShouldBeOfType<TStarsRevenueStatus>()
            .CurrentBalance.ShouldBeOfType<TStarsTonAmount>().Amount.ShouldBe(2_000_000L);

        // MetricsStore recorded exactly 2 impressions.
        var nowUnix = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var utcDay = nowUnix - nowUnix % 86_400;
        var breakdown = await metricsStore.GetBreakdownTotalsAsync(
            new StatsEntityKey(StatsEntityType.Channel, BroadcastId, 0),
            StatsMetricNames.AdImpressionsByHour,
            utcDay - 86_400,
            utcDay + 86_400);
        breakdown.Values.Sum().ShouldBe(2);
    }

    [RequiresMongoDbFact]
    public async Task Sponsored_bot_and_wildcard_views_route_revenue_correctly_and_respect_restricted_sponsored()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await SeedBotOwnerAsync(mongo.Database);
        var sponsored = new SponsoredMessagesService(mongo.Database);
        var metricsStore = new MetricsStore(mongo.Database);
        var pushedPeers = new List<(long UserId, IObject Data)>();
        var sender = new Mock<IObjectMessageSender>(MockBehavior.Loose);
        sender.Setup(s => s.PushMessageToPeerAsync(It.IsAny<Peer>(), It.IsAny<TUpdates>(), It.IsAny<long?>(),
                It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int?>(),
                It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()))
            .Callback<Peer, TUpdates, long?, long?, long?, long?, int, int?, long, PushData?, List<long>?>((peer, data, _, _, _, _, _, _, _, _, _) =>
                pushedPeers.Add((peer.PeerId, data)))
            .Returns(Task.CompletedTask);

        var channelApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        channelApp.Setup(c => c.GetAsync((long?)BroadcastId))
            .ReturnsAsync(MockChannel(BroadcastId, broadcast: true));
        const long restrictedChannelId = 800_000_800_099;
        channelApp.Setup(c => c.GetAsync((long?)restrictedChannelId))
            .ReturnsAsync(MockChannel(restrictedChannelId, broadcast: true, restrictedSponsored: true));

        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);
        userApp.Setup(u => u.GetAsync((long?)BotId))
            .ReturnsAsync(MockUser(BotId, bot: true));

        var adRevenue = new SponsoredAdRevenueService(
            sponsored, metricsStore, mongo.Database, channelApp.Object, userApp.Object, sender.Object, OptionsMonitor());
        var viewHandler = new ViewSponsoredMessageHandler(sponsored, adRevenue);

        // 1) Bot campaign
        var botRandomId = new byte[] { 1, 2, 3, 4 };
        await mongo.Database.GetCollection<SponsoredMessageDocument>("sponsored_messages").InsertOneAsync(
            new SponsoredMessageDocument
            {
                PeerType = (int)PeerType.User,
                PeerId = BotId,
                RandomId = botRandomId,
                Title = "Bot Ad",
                Message = "Try bot",
                Url = "https://example.com/bot",
                CpmNanos = 4_000_000_000L, // 2_000_000 nanos/view
                Active = true,
            });
        await viewHandler.HandleAsync(Input(ViewerId), new RequestViewSponsoredMessage { RandomId = botRandomId });

        (await TonBalanceHelper.GetBalanceAsync(mongo.Database, BotId)).ShouldBe(2_000_000L);
        pushedPeers.Any(p => p.UserId == OwnerId &&
            p.Data is TUpdates u &&
            u.Updates.OfType<TUpdateStarsRevenueStatus>().Any(r => r.Peer is TPeerUser pu && pu.UserId == BotId)).ShouldBeTrue();

        // 2) Wildcard campaign delivered to BroadcastId
        var wildcardRandomId = new byte[] { 5, 6, 7, 8 };
        await mongo.Database.GetCollection<SponsoredMessageDocument>("sponsored_messages").InsertOneAsync(
            new SponsoredMessageDocument
            {
                PeerType = (int)PeerType.Channel,
                PeerId = 0,
                RandomId = wildcardRandomId,
                Title = "Wildcard",
                Message = "Global ad",
                Url = "https://example.com/wild",
                CpmNanos = 2_000_000_000L,
                Active = true,
            });
        await sponsored.RememberDeliveryPeerAsync(
            ViewerId, wildcardRandomId, new Peer(PeerType.Channel, BroadcastId), (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        await viewHandler.HandleAsync(Input(ViewerId), new RequestViewSponsoredMessage { RandomId = wildcardRandomId });
        (await ChannelRevenueHelper.GetBalanceAsync(mongo.Database, BroadcastId, ChannelRevenueHelper.TonCurrency)).Current.ShouldBe(1_000_000L);

        // 3) RestrictedSponsored channel gets NO payout or impression
        var restrictedRandomId = new byte[] { 9, 9, 9, 9 };
        await mongo.Database.GetCollection<SponsoredMessageDocument>("sponsored_messages").InsertOneAsync(
            new SponsoredMessageDocument
            {
                PeerType = (int)PeerType.Channel,
                PeerId = restrictedChannelId,
                RandomId = restrictedRandomId,
                Title = "Blocked",
                Message = "Should not pay",
                Url = "https://example.com/blocked",
                CpmNanos = 2_000_000_000L,
                Active = true,
            });
        await viewHandler.HandleAsync(Input(ViewerId), new RequestViewSponsoredMessage { RandomId = restrictedRandomId });
        (await ChannelRevenueHelper.GetBalanceAsync(mongo.Database, restrictedChannelId, ChannelRevenueHelper.TonCurrency)).Current.ShouldBe(0L);
    }

    // =========================================================================
    // 4. Transaction TL Paired-Flag Guards & Safe BSON Deserialization
    // =========================================================================

    [Fact]
    public void Transaction_builders_enforce_paired_TL_flags_and_handle_int32_bson_without_throwing()
    {
        // Incomplete paired flags must both serialize as null so ToBytes() never throws InvalidOperationException.
        var badChannelDoc = new ChannelRevenueTransactionDocument
        {
            Id = "ch-1",
            TransactionId = "ch-1",
            PeerId = BroadcastId,
            Currency = ChannelRevenueHelper.TonCurrency,
            Amount = 1_000_000,
            Date = 1_760_000_000,
            PeerKind = StarsTransactionPeerKind.Fragment,
            TransactionDate = 1_760_000_000,
            TransactionUrl = null, // incomplete flags.5
            AdsProceedsFromDate = 1_760_000_000,
            AdsProceedsToDate = null, // incomplete flags.23
            StarrefPeerUserId = OwnerId,
            StarrefAmount = null, // incomplete flags.17
        };
        var chTl = ChannelRevenueHelper.ToTl(badChannelDoc);
        chTl.Peer.ShouldBeOfType<TStarsTransactionPeerFragment>();
        chTl.TransactionDate.ShouldBeNull();
        chTl.TransactionUrl.ShouldBeNull();
        chTl.AdsProceedsFromDate.ShouldBeNull();
        chTl.AdsProceedsToDate.ShouldBeNull();
        chTl.StarrefPeer.ShouldBeNull();
        chTl.StarrefAmount.ShouldBeNull();
        Should.NotThrow(() => chTl.ToBytes());

        // Int32 BSON fields + incomplete pairs in TonBalanceHelper & StarsBalanceHelper
        var tonBson = new BsonDocument
        {
            ["_id"] = "ton-1",
            ["TransactionId"] = "ton-1",
            ["Amount"] = new BsonInt32(500_000),
            ["Date"] = new BsonInt32(1_760_000_000),
            ["PeerKind"] = StarsTransactionPeerKind.Ads,
            ["AdsProceedsFromDate"] = new BsonInt32(1_760_000_000),
            ["AdsProceedsToDate"] = new BsonInt32(1_760_003_600),
            ["TransactionDate"] = new BsonInt32(1_760_000_000),
        };
        var tonTl = TonBalanceHelper.BsonToTl(tonBson);
        tonTl.Peer.ShouldBeOfType<TStarsTransactionPeerAds>();
        tonTl.Amount.ShouldBeOfType<TStarsTonAmount>().Amount.ShouldBe(500_000);
        tonTl.AdsProceedsFromDate.ShouldBe(1_760_000_000);
        tonTl.AdsProceedsToDate.ShouldBe(1_760_003_600);
        tonTl.TransactionDate.ShouldBeNull();
        tonTl.TransactionUrl.ShouldBeNull();
        Should.NotThrow(() => tonTl.ToBytes());

        var starsBson = new BsonDocument
        {
            ["_id"] = "stars-1",
            ["TransactionId"] = "stars-1",
            ["Amount"] = new BsonInt32(250),
            ["Date"] = new BsonInt32(1_760_000_000),
            ["TransactionUrl"] = "https://fragment.com/tx/1", // missing TransactionDate
        };
        var starsTl = StarsBalanceHelper.BsonToTl(starsBson);
        starsTl.Amount.ShouldBeOfType<TStarsAmount>().Amount.ShouldBe(250);
        starsTl.TransactionDate.ShouldBeNull();
        starsTl.TransactionUrl.ShouldBeNull();
        Should.NotThrow(() => starsTl.ToBytes());
    }

    // =========================================================================
    // 5. GetStarsRevenueWithdrawalUrlHandler (iOS Preflight, Freshness, SRP, TDLib amount=0)
    // =========================================================================

    private static GetStarsRevenueWithdrawalUrlHandler CreateWithdrawalHandler(
        IMongoDatabase db,
        UserPasswordDocument? passwordDoc,
        long? srpOwnerUserId = OwnerId,
        bool srpValid = true,
        int? deviceDateCreated = null,
        Action<MyTelegramMessengerServerOptions>? configure = null,
        int maxStars = 25_000_000)
    {
        var twoFactor = new Mock<ITwoFactorService>(MockBehavior.Loose);
        twoFactor.Setup(t => t.GetPasswordAsync(OwnerId)).ReturnsAsync(passwordDoc);
        twoFactor.Setup(t => t.GetUserIdBySrpIdAsync(It.IsAny<long>())).ReturnsAsync(srpOwnerUserId);
        twoFactor.Setup(t => t.VerifySrpAsync(OwnerId, It.IsAny<long>(), It.IsAny<byte[]>(), It.IsAny<byte[]>()))
            .ReturnsAsync(srpValid);

        var appConfig = new Mock<IAppConfigHelper>(MockBehavior.Loose);
        appConfig.Setup(a => a.GetAppConfig()).Returns(new TJsonObject
        {
            Value = new TVector<IJSONObjectValue>(
                new TJsonObjectValue { Key = "stars_revenue_withdrawal_min", Value = new TJsonNumber { Value = 1_000 } },
                new TJsonObjectValue { Key = "stars_revenue_withdrawal_max", Value = new TJsonNumber { Value = maxStars } })
        });

        return new GetStarsRevenueWithdrawalUrlHandler(
            db,
            new PeerHelper(),
            Queries(deviceDateCreated: deviceDateCreated).Object,
            twoFactor.Object,
            appConfig.Object,
            NullLogger<GetStarsRevenueWithdrawalUrlHandler>.Instance,
            OptionsMonitor(configure));
    }

    private static TInputCheckPasswordSRP ValidSrp() => new() { SrpId = 42, A = new byte[] { 1 }, M1 = new byte[] { 2 } };

    [RequiresMongoDbFact]
    public async Task Ios_preflight_runs_2fa_and_freshness_checks_before_rejecting_empty_peer()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var req = new RequestGetStarsRevenueWithdrawalUrl
        {
            Peer = new TInputPeerEmpty(),
            Password = new TInputCheckPasswordEmpty(),
        };

        var missing = await Should.ThrowAsync<RpcException>(() =>
            CreateWithdrawalHandler(mongo.Database, passwordDoc: null).HandleAsync(Input(), req));
        missing.Message.ShouldContain("PASSWORD_MISSING");

        var freshPwd = await Should.ThrowAsync<RpcException>(() =>
            CreateWithdrawalHandler(mongo.Database,
                passwordDoc: new UserPasswordDocument { PasswordUpdatedAt = DateTime.UtcNow.AddMinutes(-5) })
                .HandleAsync(Input(), req));
        freshPwd.Message.ShouldContain("PASSWORD_TOO_FRESH_");

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var freshSession = await Should.ThrowAsync<RpcException>(() =>
            CreateWithdrawalHandler(mongo.Database,
                passwordDoc: new UserPasswordDocument { PasswordUpdatedAt = DateTime.UtcNow.AddDays(-10) },
                deviceDateCreated: now - 60)
                .HandleAsync(Input(), req));
        freshSession.Message.ShouldContain("SESSION_TOO_FRESH_");

        var aged = await Should.ThrowAsync<RpcException>(() =>
            CreateWithdrawalHandler(mongo.Database,
                passwordDoc: new UserPasswordDocument { PasswordUpdatedAt = DateTime.UtcNow.AddDays(-10) },
                deviceDateCreated: now - 200_000)
                .HandleAsync(Input(), req));
        aged.Message.ShouldContain("PASSWORD_HASH_INVALID");
    }

    [RequiresMongoDbFact]
    public async Task Expired_srp_id_returns_SRP_ID_INVALID_and_tdlib_ton_amount_zero_withdraws_full_balance()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var nowUnix = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await ChannelRevenueHelper.CreditAdProceedsAsync(mongo.Database, BroadcastId, 7_500_000_000L, nowUnix);
        var agedPassword = new UserPasswordDocument { PasswordUpdatedAt = DateTime.UtcNow.AddDays(-5) };

        // Expired SRP ID
        var srpEx = await Should.ThrowAsync<RpcException>(() =>
            CreateWithdrawalHandler(mongo.Database, agedPassword, srpOwnerUserId: null)
                .HandleAsync(Input(), new RequestGetStarsRevenueWithdrawalUrl
                {
                    Peer = new TInputPeerChannel { ChannelId = BroadcastId },
                    Ton = true,
                    Amount = 0,
                    Password = ValidSrp(),
                }));
        srpEx.Message.ShouldContain("SRP_ID_INVALID");

        // TDLib ton=true, amount=0 with configured URL substitutes full TON balance
        var res = Unwrap(await CreateWithdrawalHandler(
                mongo.Database,
                agedPassword,
                configure: o => o.Stars.WithdrawalUrl = "https://fragment.example/w?p={peer_id}&c={currency}&a={amount}")
            .HandleAsync(Input(), new RequestGetStarsRevenueWithdrawalUrl
            {
                Peer = new TInputPeerChannel { ChannelId = BroadcastId },
                Ton = true,
                Amount = 0,
                Password = ValidSrp(),
            })).ShouldBeOfType<TStarsRevenueWithdrawalUrl>();
        res.Url.ShouldBe($"https://fragment.example/w?p={BroadcastId}&c=ton&a=7500000000");

        // Megagroup TON withdrawal rejected
        var megaEx = await Should.ThrowAsync<RpcException>(() =>
            CreateWithdrawalHandler(mongo.Database, agedPassword)
                .HandleAsync(Input(), new RequestGetStarsRevenueWithdrawalUrl
                {
                    Peer = new TInputPeerChannel { ChannelId = MegagroupId },
                    Ton = true,
                    Amount = 0,
                    Password = ValidSrp(),
                }));
        megaEx.Message.ShouldContain("PEER_ID_INVALID");

        // Stars amount above stars_revenue_withdrawal_max rejected with BALANCE_TOO_LOW
        await ChannelRevenueHelper.CreditAsync(mongo.Database, BroadcastId, ChannelRevenueHelper.StarsCurrency, 50_000);
        var maxEx = await Should.ThrowAsync<RpcException>(() =>
            CreateWithdrawalHandler(mongo.Database, agedPassword, maxStars: 10_000)
                .HandleAsync(Input(), new RequestGetStarsRevenueWithdrawalUrl
                {
                    Peer = new TInputPeerChannel { ChannelId = BroadcastId },
                    Ton = false,
                    Amount = 20_000,
                    Password = ValidSrp(),
                }));
        maxEx.Message.ShouldContain("BALANCE_TOO_LOW");
    }

    // =========================================================================
    // 6. GetStarsRevenueAdsAccountUrlHandler & Transactions Edge Cases
    // =========================================================================

    [RequiresMongoDbFact]
    public async Task Ads_account_url_validates_ownership_and_peer_state()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await SeedBotOwnerAsync(mongo.Database);

        var handler = new GetStarsRevenueAdsAccountUrlHandler(
            mongo.Database, new PeerHelper(), Queries().Object, OptionsMonitor());

        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(),
            new RequestGetStarsRevenueAdsAccountUrl { Peer = new TInputPeerSelf() }))).Message.ShouldContain("PEER_ID_INVALID");
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(),
            new RequestGetStarsRevenueAdsAccountUrl { Peer = new TInputPeerChannel { ChannelId = DeletedChannelId } }))).Message.ShouldContain("PEER_ID_INVALID");
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(),
            new RequestGetStarsRevenueAdsAccountUrl { Peer = new TInputPeerChannel { ChannelId = MonoforumId } }))).Message.ShouldContain("PEER_ID_INVALID");
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(AdminId),
            new RequestGetStarsRevenueAdsAccountUrl { Peer = new TInputPeerChannel { ChannelId = BroadcastId } }))).Message.ShouldContain("CHAT_WRITE_FORBIDDEN");
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(),
            new RequestGetStarsRevenueAdsAccountUrl { Peer = new TInputPeerChannel { ChannelId = BroadcastId } }))).Message.ShouldContain("UNSUPPORTED");

        var configuredHandler = new GetStarsRevenueAdsAccountUrlHandler(
            mongo.Database, new PeerHelper(), Queries().Object,
            OptionsMonitor(o => o.Stars.AdsAccountUrl = "https://ads.example/account"));
        var url = Unwrap(await configuredHandler.HandleAsync(Input(),
            new RequestGetStarsRevenueAdsAccountUrl { Peer = new TInputPeerUser { UserId = BotId } }))
            .ShouldBeOfType<TStarsRevenueAdsAccountUrl>();
        url.Url.ShouldBe("https://ads.example/account");
    }

    [RequiresMongoDbFact]
    public async Task Transactions_handlers_reject_ton_subscription_id_empty_ids_and_megagroup_ton()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var users = new Mock<IUserConverterService>(MockBehavior.Loose);
        users.Setup(u => u.GetUserListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(),
            It.IsAny<bool>(), It.IsAny<bool>())).ReturnsAsync([]);
        var chats = new Mock<IChatConverterService>(MockBehavior.Loose);
        chats.Setup(c => c.GetChannelListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(),
            It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>?>())).ReturnsAsync([]);

        var txHandler = new GetStarsTransactionsHandler(
            mongo.Database, new PeerHelper(), Queries().Object, users.Object, chats.Object,
            new StarsSubscriptionService(mongo.Database, Mock.Of<IObjectMessageSender>(), Mock.Of<IBotUpdatesSender>()));

        var subEx = await Should.ThrowAsync<RpcException>(() => txHandler.HandleAsync(Input(), new RequestGetStarsTransactions
        {
            Peer = new TInputPeerSelf(),
            Ton = true,
            SubscriptionId = "sub_123",
            Offset = "",
            Limit = 10,
        }));
        subEx.Message.ShouldContain("SUBSCRIPTION_ID_INVALID");

        var megaEx = await Should.ThrowAsync<RpcException>(() => txHandler.HandleAsync(Input(), new RequestGetStarsTransactions
        {
            Peer = new TInputPeerChannel { ChannelId = MegagroupId },
            Ton = true,
            Offset = "",
            Limit = 10,
        }));
        megaEx.Message.ShouldContain("PEER_ID_INVALID");

        var byIdHandler = new GetStarsTransactionsByIDHandler(
            mongo.Database, new PeerHelper(), Queries().Object, users.Object, chats.Object);
        var emptyEx = await Should.ThrowAsync<RpcException>(() => byIdHandler.HandleAsync(Input(), new RequestGetStarsTransactionsByID
        {
            Peer = new TInputPeerSelf(),
            Id = [],
        }));
        emptyEx.Message.ShouldContain("TRANSACTION_ID_INVALID");
    }

    // =========================================================================
    // 7. Capabilities, BusinessConnectionRightsMap, BotMethodPolicy & GetPaidMessagesRevenue
    // =========================================================================

    [Fact]
    public void ChannelFull_revenue_and_gift_capabilities_match_broadcast_megagroup_and_monoforum_rules()
    {
        var channelFullConverter = new Mock<IChannelFullConverter>(MockBehavior.Loose);
        channelFullConverter.Setup(c => c.ToChannelFull(It.IsAny<IChannelFullReadModel>()))
            .Returns(() => new TChannelFull { About = "", NotifySettings = new TPeerNotifySettings(), ChatPhoto = new TPhotoEmpty() });
        var channelFullLayered = new Mock<ILayeredService<IChannelFullConverter>>(MockBehavior.Loose);
        channelFullLayered.Setup(s => s.GetConverter(It.IsAny<int>())).Returns(channelFullConverter.Object);

        var photoConverter = new Mock<IPhotoConverter>(MockBehavior.Loose);
        var photoLayered = new Mock<ILayeredService<IPhotoConverter>>(MockBehavior.Loose);
        photoLayered.Setup(s => s.GetConverter(It.IsAny<int>())).Returns(photoConverter.Object);

        var notifyConverter = new Mock<IPeerNotifySettingsConverter>(MockBehavior.Loose);
        notifyConverter.Setup(c => c.ToPeerNotifySettings(It.IsAny<IPeerNotifySettingsReadModel?>()))
            .Returns(new TPeerNotifySettings());
        var notifyLayered = new Mock<ILayeredService<IPeerNotifySettingsConverter>>(MockBehavior.Loose);
        notifyLayered.Setup(s => s.GetConverter(It.IsAny<int>())).Returns(notifyConverter.Object);

        var mongoDb = new Mock<IMongoDatabase>(MockBehavior.Loose);
        var service = new ChatConverterService(
            Mock.Of<IQueryProcessor>(),
            Mock.Of<IPhotoAppService>(),
            Mock.Of<IChannelAppService>(),
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<ILayeredService<IChannelConverter>>(),
            photoLayered.Object,
            channelFullLayered.Object,
            Mock.Of<ILayeredService<IChannelParticipantConverter>>(),
            Mock.Of<ILayeredService<IChannelParticipantSelfConverter>>(),
            notifyLayered.Object,
            Mock.Of<ILayeredService<IChatAdminRightsConverter>>(),
            Mock.Of<IChatInviteExportedConverterService>(),
            Mock.Of<ILayeredService<IEmojiStatusConverter>>(),
            Mock.Of<IEmojiStatusResolver>(),
            Mock.Of<ILayeredService<IChatBannedRightsConverter>>(),
            Mock.Of<IBotVerificationCache>(),
            Mock.Of<IChannelBoostLevelCache>(),
            mongoDb.Object,
            Mock.Of<Microsoft.Extensions.Logging.ILogger<ChatConverterService>>());

        var fullReadModel = new Mock<IChannelFullReadModel>(MockBehavior.Loose).Object;
        var ownerReq = Input(OwnerId);
        var viewerReq = Input(ViewerId);

        var broadcastFull = service.ToChannelFull(ownerReq, MockChannel(BroadcastId, broadcast: true), null, fullReadModel)
            .ShouldBeOfType<TChannelFull>();
        broadcastFull.CanViewRevenue.ShouldBeTrue();
        broadcastFull.CanViewStarsRevenue.ShouldBeTrue();
        broadcastFull.CanViewStats.ShouldBeTrue();
        broadcastFull.StargiftsAvailable.ShouldBeTrue();

        var megagroupFull = service.ToChannelFull(ownerReq, MockChannel(MegagroupId, broadcast: false), null, fullReadModel)
            .ShouldBeOfType<TChannelFull>();
        megagroupFull.CanViewRevenue.ShouldBeFalse();
        megagroupFull.CanViewStarsRevenue.ShouldBeTrue();
        megagroupFull.CanViewStats.ShouldBeTrue();
        megagroupFull.StargiftsAvailable.ShouldBeFalse();

        var monoforumFull = service.ToChannelFull(ownerReq, MockChannel(MonoforumId, broadcast: false, isMonoforum: true), null, fullReadModel)
            .ShouldBeOfType<TChannelFull>();
        monoforumFull.CanViewRevenue.ShouldBeFalse();
        monoforumFull.CanViewStarsRevenue.ShouldBeFalse();
        monoforumFull.CanViewStats.ShouldBeFalse();
        monoforumFull.StargiftsAvailable.ShouldBeFalse();

        var nonAdminFull = service.ToChannelFull(viewerReq, MockChannel(BroadcastId, broadcast: true), null, fullReadModel)
            .ShouldBeOfType<TChannelFull>();
        nonAdminFull.CanViewRevenue.ShouldBeFalse();
        nonAdminFull.CanViewStarsRevenue.ShouldBeFalse();
        nonAdminFull.CanViewStats.ShouldBeFalse();
        nonAdminFull.StargiftsAvailable.ShouldBeTrue();
    }

    [Fact]
    public void Business_rights_deny_ton_getStarsStatus_and_bot_policy_forbids_user_only_revenue_rpcs()
    {
        var rights = BusinessBotRightsItem.None with { ViewGifts = true };
        var starsRule = BusinessConnectionRightsMap.GetRule(new RequestGetStarsStatus { Peer = new TInputPeerSelf(), Ton = false });
        starsRule.ShouldNotBeNull();
        starsRule!.IsAllowed(rights).ShouldBeTrue();

        var tonRule = BusinessConnectionRightsMap.GetRule(new RequestGetStarsStatus { Peer = new TInputPeerSelf(), Ton = true });
        tonRule.ShouldNotBeNull();
        tonRule!.IsAllowed(rights).ShouldBeFalse();

        BotMethodPolicy.IsForbiddenForBot(BotId, new RequestGetStarsRevenueStats()).ShouldBeTrue();
        BotMethodPolicy.IsForbiddenForBot(BotId, new RequestGetStarsRevenueWithdrawalUrl()).ShouldBeTrue();
        BotMethodPolicy.IsForbiddenForBot(BotId, new RequestGetStarsRevenueAdsAccountUrl()).ShouldBeTrue();
        BotMethodPolicy.IsForbiddenForBot(BotId, new RequestGetPaidMessagesRevenue()).ShouldBeTrue();
        BotMethodPolicy.IsForbiddenForBot(BotId, new RequestGetStarsStatus()).ShouldBeTrue();
        BotMethodPolicy.IsForbiddenForBot(BotId, new MyTelegram.Schema.RequestInvokeWithBusinessConnection
        {
            ConnectionId = "conn-1",
            Query = new RequestGetStarsStatus { Peer = new TInputPeerSelf() }
        }).ShouldBeFalse();
        BotMethodPolicy.IsForbiddenForBot(BotId, new RequestGetStarsTransactions()).ShouldBeFalse();
    }

    [RequiresMongoDbFact]
    public async Task GetPaidMessagesRevenue_isolates_private_vs_monoforum_validates_parent_peer_and_handles_int32()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var col = mongo.Database.GetCollection<BsonDocument>("paid_messages_revenue");
        await col.InsertManyAsync([
            new BsonDocument
            {
                ["ReceiverUserId"] = OwnerId,
                ["SenderUserId"] = ViewerId,
                ["StarsAmount"] = new BsonInt32(25),
                ["Refunded"] = false,
                ["ParentPeerId"] = BsonNull.Value,
            },
            new BsonDocument
            {
                ["ReceiverUserId"] = OwnerId,
                ["SenderUserId"] = ViewerId,
                ["StarsAmount"] = 75L,
                ["Refunded"] = false,
                ["ParentPeerId"] = MonoforumId,
            },
            new BsonDocument
            {
                ["ReceiverUserId"] = OwnerId,
                ["SenderUserId"] = ViewerId,
                ["StarsAmount"] = 50L,
                ["Refunded"] = true,
                ["ParentPeerId"] = BsonNull.Value,
            },
        ]);

        var accessHash = new Mock<IAccessHashHelper2>(MockBehavior.Loose);
        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);
        userApp.Setup(u => u.GetAsync((long?)ViewerId)).ReturnsAsync(MockUser(ViewerId));
        userApp.Setup(u => u.GetAsync((long?)OwnerId)).ReturnsAsync(MockUser(OwnerId));
        var channelApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        channelApp.Setup(c => c.GetAsync((long?)MonoforumId)).ReturnsAsync(MockChannel(MonoforumId, broadcast: false, isMonoforum: true, adminIds: [AdminId]));
        channelApp.Setup(c => c.GetAsync((long?)BroadcastId)).ReturnsAsync(MockChannel(BroadcastId, broadcast: true));

        var handler = new GetPaidMessagesRevenueHandler(
            mongo.Database, new PeerHelper(), accessHash.Object, userApp.Object, channelApp.Object);

        // Private chat revenue MUST NOT include monoforum row or refunded row
        var privateRev = Unwrap(await handler.HandleAsync(Input(OwnerId), new RequestGetPaidMessagesRevenue
        {
            UserId = new TInputUser { UserId = ViewerId },
        })).ShouldBeOfType<TPaidMessagesRevenue>();
        privateRev.StarsAmount.ShouldBe(25);

        // Monoforum revenue visible to both creator and monoforum admin
        var monoforumRev = Unwrap(await handler.HandleAsync(Input(AdminId), new RequestGetPaidMessagesRevenue
        {
            ParentPeer = new TInputPeerChannel { ChannelId = MonoforumId },
            UserId = new TInputUser { UserId = ViewerId },
        })).ShouldBeOfType<TPaidMessagesRevenue>();
        monoforumRev.StarsAmount.ShouldBe(75);

        // Non-monoforum or unauthorized caller gets PARENT_PEER_INVALID
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(OwnerId), new RequestGetPaidMessagesRevenue
        {
            ParentPeer = new TInputPeerChannel { ChannelId = BroadcastId },
            UserId = new TInputUser { UserId = ViewerId },
        }))).Message.ShouldContain("PARENT_PEER_INVALID");

        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(ViewerId), new RequestGetPaidMessagesRevenue
        {
            ParentPeer = new TInputPeerChannel { ChannelId = MonoforumId },
            UserId = new TInputUser { UserId = ViewerId },
        }))).Message.ShouldContain("PARENT_PEER_INVALID");
    }
}
