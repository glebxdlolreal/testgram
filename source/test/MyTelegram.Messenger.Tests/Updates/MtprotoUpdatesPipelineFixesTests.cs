using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using EventFlow;
using EventFlow.Aggregates;
using EventFlow.Aggregates.ExecutionResults;
using EventFlow.Commands;
using EventFlow.Core;
using EventFlow.Queries;
using EventFlow.ReadStores;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.Caching.Redis;
using MyTelegram.Converters.Responses;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Pts;
using MyTelegram.Domain.Aggregates.Updates;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Auth;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Mentions;
using MyTelegram.Messenger.Tests.SecretChat;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Impl;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Auth;
using MyTelegram.Schema.Messages;
using MyTelegram.Schema.Updates;
using MyTelegram.Services.Services;
using MyTelegram.Services.TLObjectConverters;
using StackExchange.Redis;
using AuthTAuthorization = MyTelegram.Schema.Auth.TAuthorization;
using MessengerPtsCacheItem = MyTelegram.Messenger.Services.Caching.PtsCacheItem;

namespace MyTelegram.Messenger.Tests.Updates;

public sealed class MtprotoUpdatesPipelineFixesTests
{
    [RequiresMongoDbFact]
    public async Task MongoUserPtsAllocator_SeedsFromReadModelsAndStaysContiguousAcrossRestarts()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const long userId = 2_000_777L;

        // Seed existing persisted state to verify seamless cutover without gaps
        await mongo.Database.GetCollection<BsonDocument>("eventflow-ptsreadmodel")
            .InsertOneAsync(new BsonDocument { ["_id"] = $"pts-{userId}", ["PeerId"] = userId, ["Pts"] = 40 });
        await mongo.Database.GetCollection<BsonDocument>("eventflow-updatesreadmodel")
            .InsertOneAsync(new BsonDocument { ["_id"] = "u-1", ["OwnerPeerId"] = userId, ["Pts"] = 45 });

        var allocator1 = new MongoUserPtsAllocator(mongo.Database);
        (await allocator1.NextAsync(userId)).ShouldBe(46);
        (await allocator1.NextAsync(userId, step: 3)).ShouldBe(49);

        // Simulated process restart: fresh allocator instance must resume at +1 (NOT +1000 HiLo jump!)
        var allocator2 = new MongoUserPtsAllocator(mongo.Database);
        (await allocator2.NextAsync(userId)).ShouldBe(50);

        // Concurrent allocations from independent instances must be unique and strictly contiguous
        var tasks = Enumerable.Range(0, 20)
            .Select(_ => new MongoUserPtsAllocator(mongo.Database).NextAsync(userId))
            .ToArray();
        var results = await Task.WhenAll(tasks);
        results.Order().ToArray().ShouldBe(Enumerable.Range(51, 20).ToArray());
    }

    [RequiresMongoDbFact]
    public async Task MongoGlobalSeqNoAllocator_SeedsFromLegacyCounterAndStaysContiguousAcrossRestarts()
    {
        using var mongo = EmbeddedMongoServer.Start();

        await mongo.Database.GetCollection<BsonDocument>("eventflow.counter")
            .InsertOneAsync(new BsonDocument { ["_id"] = "GlobalSeqNo-0", ["seq"] = 3L });
        await mongo.Database.GetCollection<BsonDocument>("eventflow-updatesreadmodel")
            .InsertOneAsync(new BsonDocument { ["_id"] = "u-1", ["GlobalSeqNo"] = 30_005L });

        var allocator1 = new MongoGlobalSeqNoAllocator(mongo.Database);
        (await allocator1.NextAsync()).ShouldBe(30_006L);
        (await allocator1.NextAsync(step: 2)).ShouldBe(30_008L);

        var allocator2 = new MongoGlobalSeqNoAllocator(mongo.Database);
        (await allocator2.NextAsync()).ShouldBe(30_009L);
    }

    [Fact]
    public async Task PtsHelper_IsMonotonicAndColdIncrementQtsPreservesPersistedPts()
    {
        const long userId = 2_000_888L;
        var persistedPts = new Mock<IPtsReadModel>();
        persistedPts.SetupGet(x => x.PeerId).Returns(userId);
        persistedPts.SetupGet(x => x.Pts).Returns(120);
        persistedPts.SetupGet(x => x.Qts).Returns(7);
        persistedPts.SetupGet(x => x.Seq).Returns(5);
        persistedPts.SetupGet(x => x.Date).Returns(1700000000);
        persistedPts.SetupGet(x => x.UnreadCount).Returns(3);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor
            .Setup(q => q.ProcessAsync(It.Is<GetPtsByPeerIdQuery>(x => x.PeerId == userId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(persistedPts.Object);

        var sut = new PtsHelper(queryProcessor.Object);

        // Cold cache: IncrementQtsAsync MUST load persisted Pts=120 instead of clobbering it with PtsInitId!
        var newQts = await sut.IncrementQtsAsync(userId, currentQts: 8);
        newQts.ShouldBe(8);

        var stateAfterQts = await sut.GetPtsForUserAsync(userId);
        stateAfterQts.Pts.ShouldBe(120);
        stateAfterQts.Qts.ShouldBe(8);
        stateAfterQts.UnreadCount.ShouldBe(3);

        // Monotonic PTS advance: newer PTS advances and bumps Seq; duplicate/stale PTS is a no-op
        var seqBefore = stateAfterQts.Seq;
        (await sut.IncrementPtsAsync(userId, currentPts: 121, ptsCount: 1)).ShouldBe(121);
        stateAfterQts.Pts.ShouldBe(121);
        stateAfterQts.Seq.ShouldBe(seqBefore + 1);

        // Duplicate / out-of-order PTS must NOT over-increment
        (await sut.IncrementPtsAsync(userId, currentPts: 121, ptsCount: 1)).ShouldBe(121);
        (await sut.IncrementPtsAsync(userId, currentPts: 119, ptsCount: 1)).ShouldBe(121);
        stateAfterQts.Pts.ShouldBe(121);
        stateAfterQts.Seq.ShouldBe(seqBefore + 1);
    }

    [Fact]
    public async Task PtsReadModel_And_PtsForAuthKeyIdReadModel_ApplyGlobalSeqNoAndQtsEvents()
    {
        var ptsReadModel = new PtsReadModel();
        var ctx = Mock.Of<IReadModelContext>();

        var gseqEvent = new DomainEvent<PtsAggregate, PtsId, PtsGlobalSeqNoUpdatedEvent>(
            new PtsGlobalSeqNoUpdatedEvent(2_000_123L, 999L, 5000L),
            new Metadata(), DateTimeOffset.UtcNow, PtsId.Create(2_000_123L), 1);

        await ptsReadModel.ApplyAsync(ctx, gseqEvent, CancellationToken.None);
        ptsReadModel.PeerId.ShouldBe(2_000_123L);
        ptsReadModel.GlobalSeqNo.ShouldBe(5000L);

        // Stale lower GlobalSeqNo must not regress monotonic GlobalSeqNo
        var staleEvent = new DomainEvent<PtsAggregate, PtsId, PtsGlobalSeqNoUpdatedEvent>(
            new PtsGlobalSeqNoUpdatedEvent(2_000_123L, 999L, 4000L),
            new Metadata(), DateTimeOffset.UtcNow, PtsId.Create(2_000_123L), 2);
        await ptsReadModel.ApplyAsync(ctx, staleEvent, CancellationToken.None);
        ptsReadModel.GlobalSeqNo.ShouldBe(5000L);

        // PtsForAuthKeyIdReadModel tracks QtsForAuthKeyIdUpdatedEvent
        var authReadModel = new PtsForAuthKeyIdReadModel();
        var qtsEvent = new DomainEvent<PtsAggregate, PtsId, QtsForAuthKeyIdUpdatedEvent>(
            new QtsForAuthKeyIdUpdatedEvent(2_000_123L, 999L, 17, 6000L),
            new Metadata(), DateTimeOffset.UtcNow, PtsId.Create(2_000_123L), 1);
        await authReadModel.ApplyAsync(ctx, qtsEvent, CancellationToken.None);
        authReadModel.PeerId.ShouldBe(2_000_123L);
        authReadModel.PermAuthKeyId.ShouldBe(999L);
        authReadModel.Qts.ShouldBe(17);
        authReadModel.GlobalSeqNo.ShouldBe(6000L);
    }

    [Fact]
    public async Task ReadPollVotesAndReadReactions_ReturnAuthoritativePtsWithPtsCountZero()
    {
        const long userId = 2_000_100L;
        const long targetUserId = 2_000_200L;

        var ptsHelper = new Mock<IPtsHelper>();
        ptsHelper.Setup(p => p.GetPtsForUserAsync(userId)).ReturnsAsync(new MessengerPtsCacheItem(userId, pts: 77));
        ptsHelper.Setup(p => p.GetPtsForUserAsync(targetUserId)).ReturnsAsync(new MessengerPtsCacheItem(targetUserId, pts: 999));

        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.GetPeer(It.IsAny<IInputPeer>(), userId))
            .Returns(new Peer(PeerType.User, targetUserId));

        var commandBus = new RecordingCommandBus();
        var input = SecretChatTestHarness.Input(userId, permAuthKeyId: 555L);

        // ReadPollVotesHandler must query userId (NOT targetUserId) and return PtsCount = 0
        var pollHandler = new ReadPollVotesHandler(ptsHelper.Object, peerHelper.Object, Mock.Of<IAccessHashHelper2>(), commandBus);
        var pollResult = await pollHandler.HandleAsync(input, new RequestReadPollVotes { Peer = new TInputPeerUser { UserId = targetUserId } });
        var pollAffected = pollResult.ShouldBeOfType<TRpcResult>().Result.ShouldBeOfType<TAffectedHistory>();
        pollAffected.Pts.ShouldBe(77);
        pollAffected.PtsCount.ShouldBe(0);

        // ReadReactionsHandler must return PtsCount = 0 and never call IncrementPtsAsync
        var reactionsHandler = new ReadReactionsHandler(ptsHelper.Object, peerHelper.Object, commandBus, Mock.Of<IChannelAppService>());
        var reactResult = await reactionsHandler.HandleAsync(input, new RequestReadReactions { Peer = new TInputPeerUser { UserId = targetUserId } });
        var reactAffected = reactResult.ShouldBeOfType<TRpcResult>().Result.ShouldBeOfType<TAffectedHistory>();
        reactAffected.Pts.ShouldBe(77);
        reactAffected.PtsCount.ShouldBe(0);
        ptsHelper.Verify(p => p.IncrementPtsAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<long>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task ReadMessageContentsHandler_AllocatesRealPtsPersistsUpdatesAndPushesExcludingPermAuthKeyId()
    {
        const long userId = 2_000_300L;
        const long permAuthKeyId = 888_001L;

        var msg = new Mock<IMessageReadModel>();
        msg.SetupGet(m => m.MessageId).Returns(15);
        msg.SetupGet(m => m.OwnerPeerId).Returns(userId);
        msg.SetupGet(m => m.ToPeerType).Returns(PeerType.User);
        msg.SetupGet(m => m.ToPeerId).Returns(2_000_301L);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor
            .Setup(q => q.ProcessAsync(It.IsAny<GetMessagesByOwnerAndMessageIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([msg.Object]);

        var ptsHelper = new Mock<IPtsHelper>();
        ptsHelper.Setup(p => p.GetPtsForUserAsync(userId)).ReturnsAsync(new MessengerPtsCacheItem(userId, pts: 50));
        ptsHelper.Setup(p => p.IncrementPtsAsync(userId, 51, 1, permAuthKeyId, 0)).ReturnsAsync(51);

        var idGenerator = new Mock<IIdGenerator>();
        idGenerator.Setup(g => g.NextIdAsync(IdType.Pts, userId, 1, It.IsAny<CancellationToken>())).ReturnsAsync(51);
        idGenerator.Setup(g => g.NextLongIdAsync(IdType.GlobalSeqNo, 0, 1, It.IsAny<CancellationToken>())).ReturnsAsync(7001L);

        var commandBus = new RecordingCommandBus();
        var sender = new Mock<IObjectMessageSender>();
        sender.Setup(s => s.PushMessageToPeerAsync(
                It.IsAny<Peer>(), It.IsAny<TUpdates>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(),
                It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()))
            .Returns(Task.CompletedTask);

        var mentionIntent = (MentionReadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(MentionReadIntentService));

        var handler = new ReadMessageContentsHandler(
            queryProcessor.Object,
            ptsHelper.Object,
            idGenerator.Object,
            commandBus,
            sender.Object,
            mentionIntent,
            new ReactionReadService(queryProcessor.Object, commandBus));

        var input = SecretChatTestHarness.Input(userId, permAuthKeyId: permAuthKeyId);

        // Empty list returns PtsCount = 0 without allocating PTS
        var emptyResult = await handler.HandleAsync(input, new RequestReadMessageContents { Id = [] });
        var emptyAffected = emptyResult.ShouldBeOfType<TRpcResult>().Result.ShouldBeOfType<TAffectedMessages>();
        emptyAffected.Pts.ShouldBe(50);
        emptyAffected.PtsCount.ShouldBe(0);

        // Non-empty allocates PTS=51, persists CreateUpdatesCommand & UpdatePtsCommand, pushes excluding permAuthKeyId
        var result = await handler.HandleAsync(input, new RequestReadMessageContents { Id = [15] });
        var affected = result.ShouldBeOfType<TRpcResult>().Result.ShouldBeOfType<TAffectedMessages>();
        affected.Pts.ShouldBe(51);
        affected.PtsCount.ShouldBe(1);

        commandBus.Commands.OfType<CreateUpdatesCommand>().ShouldHaveSingleItem().Pts.ShouldBe(51);
        commandBus.Commands.OfType<UpdatePtsCommand>().ShouldHaveSingleItem().NewPts.ShouldBe(51);
        sender.Verify(s => s.PushMessageToPeerAsync(
            It.Is<Peer>(p => p.PeerType == PeerType.User && p.PeerId == userId),
            It.IsAny<TUpdates>(),
            permAuthKeyId,
            null,
            null,
            null,
            51,
            null,
            7001L,
            null,
            null), Times.Once);
    }

    [Fact]
    public void DifferenceConverterService_SetsChannelFinalAndReturnsDifferenceEmptyWhenCaughtUp()
    {
        var chatConverter = new Mock<IChatConverterService>();
        chatConverter
            .Setup(c => c.ToChannelList(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IReadOnlyCollection<IChannelReadModel>>(),
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>>(), It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>?>(),
                It.IsAny<IReadOnlyCollection<long>?>()))
            .Returns([]);

        var userConverter = new Mock<IUserConverterService>();
        userConverter
            .Setup(u => u.ToUserList(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IReadOnlyCollection<IUserReadModel>>(),
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>>(), It.IsAny<IReadOnlyCollection<IContactReadModel>>(),
                It.IsAny<IReadOnlyCollection<IPrivacyReadModel>>()))
            .Returns([]);

        var msgConverter = new Mock<IMessageConverterService>();
        msgConverter
            .Setup(m => m.ToMessageList(It.IsAny<long>(), It.IsAny<IReadOnlyCollection<IMessageReadModel>>(),
                It.IsAny<IReadOnlyCollection<IPollReadModel>?>(), It.IsAny<IReadOnlyCollection<IPollAnswerVoterReadModel>?>(),
                It.IsAny<IReadOnlyCollection<IUserReactionReadModel>?>()))
            .Returns([]);

        var update = new TUpdateDeleteChannelMessages { ChannelId = 100, Messages = [1], Pts = 10, PtsCount = 1 };
        var updatesResponse = new Mock<IUpdatesResponseService>();
        updatesResponse
            .Setup(u => u.ToLayeredData(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<IUpdate>(), It.IsAny<int>()))
            .Returns(update);

        var converter = new DifferenceConverterService(
            Mock.Of<IObjectMapper>(),
            chatConverter.Object,
            userConverter.Object,
            msgConverter.Object,
            updatesResponse.Object,
            Mock.Of<IMinConstructorReducer>(),
            Mock.Of<ILayeredService<IMessageConverter>>(),
            Mock.Of<ILayeredService<IEncryptedMessageConverter>>());

        var req = SecretChatTestHarness.Input(2_000_500L, 123L);
        var emptyOutput = new GetMessageOutput([], [], [], [], [], [], [], [], [], [], [], [], false, false, pts: 10, selfUserId: 2_000_500L, limit: 100, offsetInfo: null);

        // 1) ToChannelDifference: caught up -> Final = true; truncated or output.Pts > maxPts -> Final = false
        var caughtUp = converter.ToChannelDifference(req, emptyOutput, true, [update], updatesMaxPts: 10, isFinal: true)
            .ShouldBeOfType<TChannelDifference>();
        caughtUp.Final.ShouldBeTrue();
        caughtUp.Pts.ShouldBe(10);

        var truncated = converter.ToChannelDifference(req, emptyOutput, true, [update], updatesMaxPts: 10, isFinal: false)
            .ShouldBeOfType<TChannelDifference>();
        truncated.Final.ShouldBeFalse();

        var moreAvailable = converter.ToChannelDifference(
                req,
                new GetMessageOutput([], [], [], [], [], [], [], [], [], [], [], [], false, false, pts: 15, selfUserId: 2_000_500L, limit: 100, offsetInfo: null),
                true, [update], updatesMaxPts: 10, isFinal: true)
            .ShouldBeOfType<TChannelDifference>();
        moreAvailable.Final.ShouldBeFalse();

        // 2) ToDifference: returns TDifferenceEmpty when caught up (clientPts >= finalState.Pts && clientQts >= finalState.Qts)
        var ptsReadModel = new Mock<IPtsReadModel>();
        ptsReadModel.SetupGet(x => x.Pts).Returns(25);
        ptsReadModel.SetupGet(x => x.Qts).Returns(4);
        ptsReadModel.SetupGet(x => x.Seq).Returns(0);

        var diffEmpty = converter.ToDifference(
            req, emptyOutput, ptsReadModel.Object, cachedPts: 25, limit: 100, [], [], null,
            secretChatQts: 0, encryptedMessagesTruncated: false, updatesTruncated: false,
            clientPts: 25, clientQts: 4);
        var empty = diffEmpty.ShouldBeOfType<TDifferenceEmpty>();
        empty.Seq.ShouldBeGreaterThanOrEqualTo(1);

        // When clientPts is behind boxPts, must return TDifference (so client advances its state.Pts)
        var diffBehind = converter.ToDifference(
            req, emptyOutput, ptsReadModel.Object, cachedPts: 25, limit: 100, [], [], null,
            secretChatQts: 0, encryptedMessagesTruncated: false, updatesTruncated: false,
            clientPts: 20, clientQts: 4);
        var full = diffBehind.ShouldBeOfType<TDifference>();
        full.State.Pts.ShouldBe(25);
        full.State.Seq.ShouldBeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task ImportAuthorizationHandler_AllowsCoLocatedVirtualDcAndRejectsForeignDc()
    {
        const long userId = 2_000_600L;
        var rawBytes = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var key = BitConverter.ToString(SHA1.HashData(rawBytes)).Replace("-", string.Empty);
        var cacheKey = AuthorizationCacheItem.GetCacheKey(key);

        var cacheManager = new Mock<ICacheManager<AuthorizationCacheItem>>();
        cacheManager.Setup(c => c.GetAsync(cacheKey))
            .ReturnsAsync(new AuthorizationCacheItem(userId, 111L, DcId: 2));
        cacheManager.Setup(c => c.RemoveAsync(cacheKey)).Returns(Task.CompletedTask);

        var userModel = new Mock<IUserReadModel>();
        userModel.SetupGet(u => u.UserId).Returns(userId);
        userModel.SetupGet(u => u.IsDeleted).Returns(false);

        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(u => u.GetAsync(userId)).ReturnsAsync(userModel.Object);

        var photoAppService = new Mock<IPhotoAppService>();
        photoAppService.Setup(p => p.GetPhotosAsync(userModel.Object, It.IsAny<IContactReadModel?>()))
            .ReturnsAsync([]);

        var userConverter = new Mock<IUserConverterService>();
        userConverter.Setup(u => u.ToUser(It.IsAny<IRequestWithAccessHashKeyId>(), userModel.Object, It.IsAny<IReadOnlyCollection<IPhotoReadModel>?>(),
                It.IsAny<IContactReadModel?>(), It.IsAny<IContactReadModel?>(), It.IsAny<IReadOnlyCollection<IPrivacyReadModel>?>()))
            .Returns(new TUser { Id = userId });

        var authConverter = new Mock<IAuthorizationConverter>();
        authConverter.Setup(a => a.CreateAuthorization(It.IsAny<IUser>()))
            .Returns(new AuthTAuthorization { User = new TUser { Id = userId } });
        var layeredAuth = new Mock<ILayeredService<IAuthorizationConverter>>();
        layeredAuth.Setup(l => l.GetConverter(It.IsAny<int>())).Returns(authConverter.Object);

        // Co-located DC 1 & DC 2 sharing IP 10.0.0.1 -> MUST succeed!
        var coLocatedOpts = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        coLocatedOpts.SetupGet(o => o.CurrentValue).Returns(new MyTelegramMessengerServerOptions
        {
            ThisDcId = 1,
            DcOptions =
            [
                new DcOption { Id = 1, IpAddress = "10.0.0.1", Port = 443, Enabled = true },
                new DcOption { Id = 2, IpAddress = "10.0.0.1", Port = 443, Enabled = true }
            ]
        });

        var okHandler = new ImportAuthorizationHandler(
            Mock.Of<IHashHelper>(),
            cacheManager.Object,
            Mock.Of<IEventBus>(),
            userAppService.Object,
            layeredAuth.Object,
            userConverter.Object,
            photoAppService.Object,
            NullLogger<ImportAuthorizationHandler>.Instance,
            Mock.Of<MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard>(),
            coLocatedOpts.Object);

        var auth = await okHandler.HandleAsync(
            SecretChatTestHarness.Input(0, 777L),
            new RequestImportAuthorization { Id = userId, Bytes = rawBytes });
        auth.ShouldBeOfType<TRpcResult>().Result.ShouldBeOfType<AuthTAuthorization>();

        // Foreign DC 2 with different IP 10.0.0.2 -> MUST reject with AUTH_BYTES_INVALID!
        var foreignOpts = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        foreignOpts.SetupGet(o => o.CurrentValue).Returns(new MyTelegramMessengerServerOptions
        {
            ThisDcId = 1,
            DcOptions =
            [
                new DcOption { Id = 1, IpAddress = "10.0.0.1", Port = 443, Enabled = true },
                new DcOption { Id = 2, IpAddress = "10.0.0.2", Port = 443, Enabled = true }
            ]
        });

        var rejectHandler = new ImportAuthorizationHandler(
            Mock.Of<IHashHelper>(),
            cacheManager.Object,
            Mock.Of<IEventBus>(),
            userAppService.Object,
            layeredAuth.Object,
            userConverter.Object,
            photoAppService.Object,
            NullLogger<ImportAuthorizationHandler>.Instance,
            Mock.Of<MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard>(),
            foreignOpts.Object);

        var ex = await Should.ThrowAsync<RpcException>(() => rejectHandler.HandleAsync(
            SecretChatTestHarness.Input(0, 777L),
            new RequestImportAuthorization { Id = userId, Bytes = rawBytes }));
        ex.RpcError.Message.ShouldBe("AUTH_BYTES_INVALID");
    }

    [Fact]
    public async Task SendMessageHandler_DuplicateRandomId_ThrowsRandomIdDuplicateRpcError()
    {
        var db = new Mock<IDatabase>();
        db.Setup(d => d.StringSetAsync(
                It.IsAny<RedisKey>(),
                It.IsAny<RedisValue>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<bool>(),
                When.NotExists,
                It.IsAny<CommandFlags>()))
            .ReturnsAsync(false);
        db.Setup(d => d.StringSetAsync(
                It.IsAny<RedisKey>(),
                It.IsAny<RedisValue>(),
                It.IsAny<TimeSpan?>(),
                When.NotExists,
                It.IsAny<CommandFlags>()))
            .ReturnsAsync(false);

        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(r => r.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(db.Object);

        var handler = new SendMessageHandler(
            Mock.Of<IMessageAppService>(),
            Mock.Of<IPeerHelper>(),
            Mock.Of<IChannelAppService>(),
            Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions()),
            Mock.Of<IQueryProcessor>(),
            redis.Object,
            Mock.Of<IMongoDatabase>(),
            Mock.Of<MyTelegram.Messenger.Services.Bots.IBotFatherBotService>(),
            Mock.Of<MyTelegram.Messenger.Services.Premium.IPremiumBotService>(),
            Mock.Of<IObjectMessageSender>(),
            Mock.Of<IPrivacyAppService>(),
            Mock.Of<IMessageEffectAppService>(),
            NullLogger<SendMessageHandler>.Instance,
            Mock.Of<MyTelegram.Messenger.Services.Bots.IBotBroadcastLimiter>());

        var ex = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            SecretChatTestHarness.Input(2_000_700L, 123L),
            new RequestSendMessage
            {
                Peer = new TInputPeerUser { UserId = 2_000_701L },
                Message = "duplicate test",
                RandomId = 424242L
            }));

        ex.RpcError.ErrorCode.ShouldBe(500);
        ex.RpcError.Message.ShouldBe("RANDOM_ID_DUPLICATE");
    }

    [Fact]
    public async Task MessageAppService_GetChannelDifferenceAsync_WithEmptyMessageIds_DoesNotQueryMessageHistory()
    {
        var queryProcessor = new Mock<IQueryProcessor>(MockBehavior.Strict);
        var appService = new MessageAppService(
            Mock.Of<MyTelegram.Messenger.Services.Bots.IUrlAuthService>(),
            queryProcessor.Object,
            Mock.Of<ICommandBus>(),
            Mock.Of<IObjectMapper>(),
            Mock.Of<IPeerHelper>(),
            Mock.Of<IPhotoAppService>(),
            Mock.Of<IChannelAppService>(),
            Mock.Of<IUserAppService>(),
            Mock.Of<IPrivacyAppService>(),
            Mock.Of<IContactAppService>(),
            Mock.Of<IOffsetHelper>(),
            Mock.Of<IDataEncryptionHelper>(),
            Mock.Of<IOptionsMonitor<MyTelegramMessengerServerOptions>>(),
            Mock.Of<IIdGenerator>(),
            Mock.Of<IPrivateChatNoForwardsService>(),
            Mock.Of<IObjectMessageSender>(),
            Mock.Of<MyTelegram.Messenger.Services.Scheduled.IScheduledMessageStore>(),
            Mock.Of<MyTelegram.Messenger.Services.VideoProcessing.IVideoProcessingService>(),
            Mock.Of<MyTelegram.Messenger.Services.Entities.IMessageEntityService>(),
            Mock.Of<MyTelegram.Messenger.Services.Business.IQuickReplyService>(),
            Mock.Of<MyTelegram.Messenger.Services.Boosts.IBoostService>(),
            Mock.Of<MyTelegram.Messenger.Services.Channels.ISlowModeTracker>());

        // Empty MessageIds + empty Users/Chats: must NOT invoke GetMessagesQuery at all (MockBehavior.Strict fails on any call)!
        var output = await appService.GetChannelDifferenceAsync(
            new GetDifferenceInput(2_000_100L, 2_000_100L, pts: 42, limit: 100, messageIds: [], users: [], chats: []));

        output.MessageList.ShouldBeEmpty();
        output.Pts.ShouldBe(42);
        output.HasMoreData.ShouldBeFalse();
    }

    private sealed class RecordingCommandBus : ICommandBus
    {
        public List<ICommand> Commands { get; } = [];

        public Task<TExecutionResult> PublishAsync<TAggregate, TIdentity, TExecutionResult>(
            ICommand<TAggregate, TIdentity, TExecutionResult> command,
            CancellationToken cancellationToken = default)
            where TAggregate : IAggregateRoot<TIdentity>
            where TIdentity : IIdentity
            where TExecutionResult : IExecutionResult
        {
            Commands.Add(command);
            return Task.FromResult((TExecutionResult)ExecutionResult.Success());
        }
    }
}
