using EventFlow.Aggregates;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Domain.Aggregates.Channel;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Stats;
using MyTelegram.Messenger.Services.Stats.Ingestion;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Stats;

namespace MyTelegram.Messenger.Tests.Stats;

public class Track3StatsTests
{
    private const long ChannelId = 800_000_099_001;
    private const long RepostChannelId = 800_000_099_002;
    private const long AdminUserId = 2_050_001;
    private const long InviterUserId = 2_050_002;
    private const long JoinedUserId = 2_050_003;

    private static IRequestInput CreateInput(long userId = 2_050_001)
    {
        var input = new Mock<IRequestInput>(MockBehavior.Loose);
        input.SetupGet(x => x.UserId).Returns(userId);
        input.SetupGet(x => x.Layer).Returns(224);
        return input.Object;
    }

    private static IDomainEvent<TAggregate, TIdentity, TEvent> WrapEvent<TAggregate, TIdentity, TEvent>(TEvent ev)
        where TAggregate : IAggregateRoot<TIdentity>
        where TIdentity : global::EventFlow.Core.IIdentity
        where TEvent : IAggregateEvent<TAggregate, TIdentity>
    {
        var mock = new Mock<IDomainEvent<TAggregate, TIdentity, TEvent>>();
        mock.SetupGet(e => e.AggregateEvent).Returns(ev);
        return mock.Object;
    }

    [RequiresMongoDbFact]
    public async Task StatsIvRecorder_populates_IvInteractionsGraph_and_ViewsBySourceGraph()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var metricsStore = new MetricsStore(mongo.Database);
        var ivRecorder = new StatsIvRecorder(metricsStore);

        var today = (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 86_400) * 86_400;
        var yesterday = today - 86_400;

        await ivRecorder.RecordIvViewAsync(ChannelId, yesterday, 12);
        await ivRecorder.RecordIvViewAsync(ChannelId, today, 20);
        await ivRecorder.RecordIvShareAsync(ChannelId, today, 3);
        await ivRecorder.RecordViewBySourceAsync(ChannelId, "Followers", today, 40, messageId: 10);
        await ivRecorder.RecordViewBySourceAsync(ChannelId, "URL", today, 15, messageId: 10);

        var channel = new Mock<IChannelReadModel>(MockBehavior.Loose);
        channel.SetupGet(c => c.ChannelId).Returns(ChannelId);
        channel.SetupGet(c => c.ParticipantsCount).Returns(50);

        var qp = new Mock<IQueryProcessor>(MockBehavior.Loose);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetChannelByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channel.Object);

        var service = new StatsService(
            metricsStore,
            new GraphBuilder(new FakeAsyncGraphStore()),
            Mock.Of<IUserConverterService>(),
            Mock.Of<IChatConverterService>(),
            Mock.Of<IPublicForwardStore>(),
            Mock.Of<IAsyncGraphStore>(),
            Mock.Of<IMessageConverterService>(),
            Mock.Of<IMessageAppService>(),
            qp.Object,
            mongo.Database,
            StatsTestOptions.Create());

        var stats = (TBroadcastStats)await service.GetBroadcastStatsAsync(CreateInput(), ChannelId, dark: false);

        var ivGraph = stats.IvInteractionsGraph.ShouldBeOfType<TStatsGraph>();
        ivGraph.Json.Data.ShouldContain("\"iv_views\"");
        ivGraph.Json.Data.ShouldContain("\"iv_shares\"");

        var sourceGraph = stats.ViewsBySourceGraph.ShouldBeOfType<TStatsGraph>();
        sourceGraph.Json.Data.ShouldContain("Followers");
        sourceGraph.Json.Data.ShouldContain("URL");
    }

    [RequiresMongoDbFact]
    public async Task MessageMetricsSubscriber_records_ViewsBySource_and_InstantView_metrics()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var metricsStore = new MetricsStore(mongo.Database);
        var subscriber = new MessageMetricsSubscriber(metricsStore);

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var ivMedia = new TMessageMediaWebPage
        {
            Webpage = new TWebPage
            {
                Id = 999,
                Url = "https://example.com/article",
                DisplayUrl = "example.com/article",
                CachedPage = new TPage { Url = "https://example.com/article", Blocks = [], Photos = [], Documents = [] }
            }
        };

        var msgItem = new MessageItem(
            OwnerPeer: new Peer(PeerType.Channel, ChannelId),
            ToPeer: new Peer(PeerType.Channel, ChannelId),
            SenderPeer: new Peer(PeerType.User, AdminUserId),
            SenderUserId: AdminUserId,
            MessageId: 101,
            Message: "Check this IV post",
            Date: now,
            RandomId: 12345,
            IsOut: true,
            Media: ivMedia,
            Views: 5);

        await subscriber.HandleAsync(
            WrapEvent<MessageAggregate, MessageId, OutboxMessageCreatedEvent>(
                new OutboxMessageCreatedEvent(RequestInfo.Empty, msgItem, null, null, false, 0, null, null)),
            CancellationToken.None);

        await subscriber.HandleAsync(
            WrapEvent<MessageAggregate, MessageId, MessageForwardedEvent>(
                new MessageForwardedEvent(RequestInfo.Empty, 98765, msgItem)),
            CancellationToken.None);

        var today = StatsIngestionTime.ToUtcDay(now);
        var entity = new StatsEntityKey(StatsEntityType.Channel, ChannelId, 0);

        (await metricsStore.AggregateAsync(entity, StatsMetricNames.IvViews, today, today)).ShouldBe(5);
        (await metricsStore.AggregateAsync(entity, StatsMetricNames.IvShares, today, today)).ShouldBe(1);

        var sourceTotals = await metricsStore.GetBreakdownTotalsAsync(entity, StatsMetricNames.Views, today, today);
        sourceTotals["Followers"].ShouldBe(5);
    }

    [RequiresMongoDbFact]
    public async Task ModerationMetricsSubscriber_records_TopAdmins_and_TopInviters_for_megagroup()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var metricsStore = new MetricsStore(mongo.Database);

        var megagroup = new Mock<IChannelReadModel>(MockBehavior.Loose);
        megagroup.SetupGet(c => c.ChannelId).Returns(ChannelId);
        megagroup.SetupGet(c => c.MegaGroup).Returns(true);
        megagroup.SetupGet(c => c.CreatorId).Returns(AdminUserId);
        megagroup.SetupGet(c => c.AdminList).Returns([]);

        var channelAppService = new Mock<IChannelAppService>();
        channelAppService.Setup(c => c.GetAsync(It.Is<long?>(id => id == ChannelId))).ReturnsAsync(megagroup.Object);

        var subscriber = new ModerationMetricsSubscriber(
            metricsStore,
            channelAppService.Object,
            NullLogger<ModerationMetricsSubscriber>.Instance);

        var adminReq = RequestInfo.Empty with { UserId = AdminUserId };

        // 1. Admin deletes a message
        await subscriber.HandleAsync(
            WrapEvent<MessageAggregate, MessageId, ChannelMessageDeletedEvent>(
                new ChannelMessageDeletedEvent(adminReq, ChannelId, 55, false, null, null, null)),
            CancellationToken.None);

        // 2. Admin kicks a member (Kicked=true, Banned=true)
        await subscriber.HandleAsync(
            WrapEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberBannedRightsChangedEvent>(
                new ChannelMemberBannedRightsChangedEvent(
                    adminReq, AdminUserId, ChannelId, JoinedUserId, false,
                    kicked: true, kickedBy: AdminUserId, left: true, banned: true,
                    removedFromKicked: false, removedFromBanned: false,
                    ChatBannedRights.FromValue(1, 0),
                    isAdmin: false, wasActiveMember: true)),
            CancellationToken.None);

        // 3. Admin restricts a member without kicking (Kicked=false, Banned=true)
        await subscriber.HandleAsync(
            WrapEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberBannedRightsChangedEvent>(
                new ChannelMemberBannedRightsChangedEvent(
                    adminReq, AdminUserId, ChannelId, JoinedUserId, false,
                    kicked: false, kickedBy: 0, left: false, banned: true,
                    removedFromKicked: false, removedFromBanned: false,
                    ChatBannedRights.FromValue(2, 0),
                    isAdmin: false, wasActiveMember: true)),
            CancellationToken.None);

        // 4. Inviter invites a new member
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await subscriber.HandleAsync(
            WrapEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberCreatedEvent>(
                new ChannelMemberCreatedEvent(
                    RequestInfo.Empty, ChannelId, JoinedUserId, InviterUserId, now,
                    isRejoin: false, bannedRights: null, isBot: false, chatInviteId: null,
                    ChatJoinType.InvitedByAdmin, isBroadcast: false, subscriptionUntilDate: null,
                    untilDate: 0, kicked: false, kickedBy: 0)),
            CancellationToken.None);

        var today = StatsIngestionTime.ToUtcDay(now);
        var top = await metricsStore.GetTopEntitiesAsync(ChannelId, today, today);

        var topAdmin = top.Admins.ShouldHaveSingleItem();
        topAdmin.UserId.ShouldBe(AdminUserId);
        topAdmin.Deleted.ShouldBe(1);
        topAdmin.Kicked.ShouldBe(1);
        topAdmin.Banned.ShouldBe(1);

        var topInviter = top.Inviters.ShouldHaveSingleItem();
        topInviter.UserId.ShouldBe(InviterUserId);
        topInviter.Invitations.ShouldBe(1);
    }

    [RequiresMongoDbFact]
    public async Task StatsService_GetStoryPublicForwardsAsync_maps_TPublicForwardStory_for_story_reposts()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var stories = mongo.Database.GetCollection<StoryDocument>("stories");
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Source story on ChannelId
        await stories.InsertOneAsync(new StoryDocument
        {
            Id = ObjectId.GenerateNewId(),
            OwnerPeerId = ChannelId,
            OwnerPeerType = StoryHelper.PeerTypeChannel,
            StoryId = 7,
            Date = now - 300,
            ExpireDate = now + 86_400,
            MediaType = StoryHelper.MediaTypePhoto,
            MediaFileId = 7001
        });

        // Repost story on RepostChannelId
        await stories.InsertOneAsync(new StoryDocument
        {
            Id = ObjectId.GenerateNewId(),
            OwnerPeerId = RepostChannelId,
            OwnerPeerType = StoryHelper.PeerTypeChannel,
            StoryId = 19,
            Date = now - 60,
            ExpireDate = now + 86_400,
            MediaType = StoryHelper.MediaTypePhoto,
            MediaFileId = 7002,
            FwdFromPeerId = ChannelId,
            FwdFromPeerType = StoryHelper.PeerTypeChannel,
            FwdFromStoryId = 7
        });

        var forwardStore = new PublicForwardStore(mongo.Database);
        await forwardStore.RecordAsync(
            new ForwardSourceKey(ForwardSourceType.Story, ChannelId, 7),
            new PublicForwardRecord(
                RepostChannelId, 19, PublicForwardIngestionSubscriber.ComputeOrderKey(now - 60, 19),
                ForwardTargetType.Story, PeerType.Channel));

        var chatConverter = new Mock<IChatConverterService>();
        chatConverter.Setup(c => c.GetChannelListAsync(
                It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(),
                It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>?>(), It.IsAny<int>()))
            .ReturnsAsync(new List<IChat>
            {
                new TChannel { Id = RepostChannelId, Title = "Reposter", Photo = new TChatPhotoEmpty() }
            });

        var service = new StatsService(
            new MetricsStore(mongo.Database),
            new GraphBuilder(new FakeAsyncGraphStore()),
            Mock.Of<IUserConverterService>(),
            chatConverter.Object,
            forwardStore,
            Mock.Of<IAsyncGraphStore>(),
            Mock.Of<IMessageConverterService>(),
            Mock.Of<IMessageAppService>(),
            Mock.Of<IQueryProcessor>(),
            mongo.Database,
            StatsTestOptions.Create());

        var result = (TPublicForwards)await service.GetStoryPublicForwardsAsync(
            CreateInput(), new Peer(PeerType.Channel, ChannelId), storyId: 7, offset: "", limit: 20);

        result.Count.ShouldBe(1);
        var forward = result.Forwards.ShouldHaveSingleItem().ShouldBeOfType<TPublicForwardStory>();
        forward.Peer.ShouldBeOfType<TPeerChannel>().ChannelId.ShouldBe(RepostChannelId);
        forward.Story.ShouldBeOfType<TStoryItem>().Id.ShouldBe(19);
        result.Chats.ShouldContain(c => c.Id == RepostChannelId);
    }
}
