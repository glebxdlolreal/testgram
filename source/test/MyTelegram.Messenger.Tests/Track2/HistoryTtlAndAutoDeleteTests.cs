using EventFlow;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Channel;
using MyTelegram.Domain.Aggregates.Dialog;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Domain.Shared;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.HistoryTTL;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Mentions;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Messages;
using MyTelegram.Services.Services;
using Shouldly;

namespace MyTelegram.Messenger.Tests.Track2;

public sealed class HistoryTtlAndAutoDeleteTests
{
    private const long UserA = 50_001;
    private const long UserB = 50_002;
    private const long ChannelIdValue = 800_000_950_001;

    private static T Unwrap<T>(IObject? obj) where T : class =>
        (obj is TRpcResult rpc ? rpc.Result : obj).ShouldBeOfType<T>();

    private static IRequestInput MakeInput(long userId = UserA)
    {
        var mock = new Mock<IRequestInput>(MockBehavior.Loose);
        mock.SetupGet(x => x.UserId).Returns(userId);
        mock.SetupGet(x => x.AuthKeyId).Returns(300L);
        mock.SetupGet(x => x.PermAuthKeyId).Returns(300L);
        mock.SetupGet(x => x.Layer).Returns(224);
        mock.SetupGet(x => x.ReqMsgId).Returns(888L);
        return mock.Object;
    }

    private static IMongoDatabase MockMongo()
    {
        var col = new Mock<IMongoCollection<BsonDocument>>(MockBehavior.Loose);
        col.Setup(x => x.FindOneAndUpdateAsync(
                It.IsAny<FilterDefinition<BsonDocument>>(),
                It.IsAny<UpdateDefinition<BsonDocument>>(),
                It.IsAny<FindOneAndUpdateOptions<BsonDocument, BsonDocument>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BsonDocument("seq", 1L));
        var db = new Mock<IMongoDatabase>(MockBehavior.Loose);
        db.Setup(x => x.GetCollection<BsonDocument>(It.IsAny<string>(), It.IsAny<MongoCollectionSettings>()))
            .Returns(col.Object);
        return db.Object;
    }

    [Fact]
    public async Task DefaultHistoryTtlHandlers_AndCreateChatHandler_UseStoreAndValidateRange()
    {
        var store = new Mock<IUserDefaultHistoryTtlStore>();
        store.Setup(x => x.GetAsync(UserA, It.IsAny<CancellationToken>())).ReturnsAsync(86400);

        var getHandler = new GetDefaultHistoryTTLHandler(store.Object);
        var current = Unwrap<TDefaultHistoryTTL>(await getHandler.HandleAsync(MakeInput(UserA), new RequestGetDefaultHistoryTTL()));
        current.Period.ShouldBe(86400);

        var setHandler = new SetDefaultHistoryTTLHandler(store.Object);
        Unwrap<TBoolTrue>(await setHandler.HandleAsync(MakeInput(UserA), new RequestSetDefaultHistoryTTL { Period = 604800 }));
        store.Verify(x => x.SetAsync(UserA, 604800, It.IsAny<CancellationToken>()), Times.Once);

        var exNeg = await Should.ThrowAsync<RpcException>(() => setHandler.HandleAsync(MakeInput(UserA), new RequestSetDefaultHistoryTTL { Period = -1 }));
        exNeg.RpcError.Message.ShouldBe("TTL_PERIOD_INVALID");

        var exBig = await Should.ThrowAsync<RpcException>(() => setHandler.HandleAsync(MakeInput(UserA), new RequestSetDefaultHistoryTTL { Period = 31536001 }));
        exBig.RpcError.Message.ShouldBe("TTL_PERIOD_INVALID");

        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var idGen = new Mock<IIdGenerator>(MockBehavior.Loose);
        idGen.Setup(x => x.NextLongIdAsync(IdType.ChannelId, It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(ChannelIdValue);
        var createChatHandler = new CreateChatHandler(
            commandBus.Object,
            idGen.Object,
            Mock.Of<IRandomHelper>(),
            Mock.Of<IQueryProcessor>(),
            new PeerHelper(),
            Mock.Of<IPrivacyAppService>(),
            Mock.Of<IBlockCacheAppService>(),
            store.Object);

        await createChatHandler.HandleAsync(MakeInput(UserA), new RequestCreateChat
        {
            Title = "Auto-TTL Group",
            Users = [new TInputUser { UserId = UserB, AccessHash = 1 }]
        });

        commandBus.Verify(x => x.PublishAsync(
            It.Is<CreateChannelCommand>(c => c.TtlPeriod == 86400 && c.TtlFromDefaultSetting),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SetHistoryTTLHandler_UpdatesBothDialogsIn1on1_AndChannelAggregateInSupergroup()
    {
        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var eventBus = new Mock<IEventBus>(MockBehavior.Loose);
        var pushed = new List<(Peer Peer, TUpdates Data)>();
        var sender = new Mock<IObjectMessageSender>(MockBehavior.Loose);
        sender.Setup(x => x.PushMessageToPeerAsync(It.IsAny<Peer>(), It.IsAny<TUpdates>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()))
            .Callback((Peer p, TUpdates u, long? _, long? _, long? _, long? _, int _, int? _, long _, PushData? _, List<long>? _) => pushed.Add((p, u)))
            .Returns(Task.CompletedTask);
        var msgApp = new Mock<IMessageAppService>(MockBehavior.Loose);
        var qp = new Mock<IQueryProcessor>(MockBehavior.Loose);

        var ch = new Mock<IChannelReadModel>(MockBehavior.Loose);
        ch.SetupGet(c => c.ChannelId).Returns(ChannelIdValue);
        var channelApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        channelApp.Setup(x => x.GetAsync(It.Is<long?>(id => id == ChannelIdValue))).ReturnsAsync(ch.Object);
        channelApp.Setup(x => x.GetChannelFullAsync(ChannelIdValue)).ReturnsAsync(Mock.Of<IChannelFullReadModel>());

        var handler = new SetHistoryTTLHandler(
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(),
            channelApp.Object,
            Mock.Of<IChannelAdminRightsChecker>(),
            qp.Object,
            commandBus.Object,
            eventBus.Object,
            MockMongo(),
            msgApp.Object,
            sender.Object);

        var res1 = Unwrap<TUpdates>(await handler.HandleAsync(MakeInput(UserA), new RequestSetHistoryTTL
        {
            Peer = new TInputPeerUser { UserId = UserB, AccessHash = 1 },
            Period = 86400
        }));
        res1.Updates.OfType<TUpdatePeerHistoryTTL>().Single().TtlPeriod.ShouldBe(86400);

        commandBus.Verify(x => x.PublishAsync(
            It.Is<SetDialogTtlPeriodCommand>(c => c.OwnerId == UserA && c.ToPeer.PeerId == UserB && c.TtlPeriod == 86400),
            It.IsAny<CancellationToken>()), Times.Once);
        commandBus.Verify(x => x.PublishAsync(
            It.Is<SetDialogTtlPeriodCommand>(c => c.OwnerId == UserB && c.ToPeer.PeerId == UserA && c.TtlPeriod == 86400),
            It.IsAny<CancellationToken>()), Times.Once);
        pushed.ShouldContain(x => x.Peer.PeerType == PeerType.User && x.Peer.PeerId == UserB && x.Data.Updates.OfType<TUpdatePeerHistoryTTL>().Any());

        var res2 = Unwrap<TUpdates>(await handler.HandleAsync(MakeInput(UserA), new RequestSetHistoryTTL
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelIdValue, AccessHash = 1 },
            Period = 3600
        }));
        res2.Updates.OfType<TUpdatePeerHistoryTTL>().Single().TtlPeriod.ShouldBe(3600);
        commandBus.Verify(x => x.PublishAsync(
            It.Is<SetChannelTtlPeriodCommand>(c => c.TtlPeriod == 3600),
            It.IsAny<CancellationToken>()), Times.Once);
        pushed.ShouldContain(x => x.Peer.PeerType == PeerType.Channel && x.Peer.PeerId == ChannelIdValue && x.Data.Updates.OfType<TUpdatePeerHistoryTTL>().Any());
    }

    [RequiresMongoDbFact]
    public async Task UserDefaultHistoryTtlStore_AndMessageAutoDeleteService_UseActualFieldsAndEventFlowDeletes()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;

        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);
        var legacyUser = new Mock<IUserReadModel>(MockBehavior.Loose);
        legacyUser.SetupGet(u => u.DefaultHistoryTTL).Returns(7200);
        userApp.Setup(x => x.GetAsync(It.Is<long?>(id => id == UserB))).ReturnsAsync(legacyUser.Object);

        var store = new UserDefaultHistoryTtlStore(db, userApp.Object);
        (await store.GetAsync(UserB)).ShouldBe(7200);
        await store.SetAsync(UserA, 86400);
        (await store.GetAsync(UserA)).ShouldBe(86400);

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await db.GetCollection<BsonDocument>("eventflow-dialogreadmodel").InsertOneAsync(new BsonDocument
        {
            ["_id"] = "dialogreadmodel-non-underscore-key",
            ["OwnerId"] = UserA,
            ["ToPeerType"] = (int)PeerType.User,
            ["ToPeerId"] = UserB,
            ["TtlPeriod"] = 60
        });
        await db.GetCollection<BsonDocument>("eventflow-channelfullreadmodel").InsertOneAsync(new BsonDocument
        {
            ["_id"] = $"channelfull-{ChannelIdValue}",
            ["ChannelId"] = ChannelIdValue,
            ["TtlPeriod"] = 60
        });
        await db.GetCollection<BsonDocument>("eventflow-messagereadmodel").InsertManyAsync(
        [
            new BsonDocument { ["_id"] = "m1", ["OwnerPeerId"] = UserA, ["ToPeerType"] = (int)PeerType.User, ["ToPeerId"] = UserB, ["MessageId"] = 101, ["Date"] = now - 120, ["TtlPeriod"] = 60 },
            new BsonDocument { ["_id"] = "m2", ["OwnerPeerId"] = UserA, ["ToPeerType"] = (int)PeerType.User, ["ToPeerId"] = UserB, ["MessageId"] = 102, ["Date"] = now - 10, ["TtlPeriod"] = 60 },
            new BsonDocument { ["_id"] = "m3", ["OwnerPeerId"] = ChannelIdValue, ["ToPeerType"] = (int)PeerType.Channel, ["ToPeerId"] = ChannelIdValue, ["MessageId"] = 201, ["Date"] = now - 120, ["TtlPeriod"] = 60 }
        ]);

        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var idGen = new Mock<IIdGenerator>(MockBehavior.Loose);
        idGen.Setup(x => x.NextIdAsync(IdType.Pts, It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(50);
        idGen.Setup(x => x.NextLongIdAsync(IdType.GlobalSeqNo, It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(999L);

        var pushed = new List<(Peer Peer, TUpdates Data)>();
        var sender = new Mock<IObjectMessageSender>(MockBehavior.Loose);
        sender.Setup(x => x.PushMessageToPeerAsync(It.IsAny<Peer>(), It.IsAny<TUpdates>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()))
            .Callback((Peer p, TUpdates u, long? _, long? _, long? _, long? _, int _, int? _, long _, PushData? _, List<long>? _) => pushed.Add((p, u)))
            .Returns(Task.CompletedTask);

        var svc = new MessageAutoDeleteService(
            db,
            commandBus.Object,
            Mock.Of<IQueryProcessor>(),
            idGen.Object,
            Mock.Of<IPtsHelper>(),
            sender.Object,
            Mock.Of<IMentionCleanupService>(),
            NullLogger<MessageAutoDeleteService>.Instance);

        var deletedCount = await svc.DeleteExpiredMessagesAsync();
        deletedCount.ShouldBe(2);

        commandBus.Verify(x => x.PublishAsync(It.IsAny<DeleteMessageCommand>(), It.IsAny<CancellationToken>()), Times.Once);
        commandBus.Verify(x => x.PublishAsync(It.IsAny<DeleteChannelMessageCommand>(), It.IsAny<CancellationToken>()), Times.Once);
        pushed.ShouldContain(x => x.Peer.PeerType == PeerType.User && x.Peer.PeerId == UserA && x.Data.Updates.OfType<TUpdateDeleteMessages>().Any(d => d.Messages.Contains(101)));
        pushed.ShouldContain(x => x.Peer.PeerType == PeerType.Channel && x.Peer.PeerId == ChannelIdValue && x.Data.Updates.OfType<TUpdateDeleteChannelMessages>().Any(d => d.Messages.Contains(201)));
    }
}
