using EventFlow;
using EventFlow.Queries;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Domain.Aggregates.Pts;
using MyTelegram.Domain.Aggregates.Updates;
using MyTelegram.Domain.Shared;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Discussion;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Mentions;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Messages;
using MyTelegram.Services.Services;
using Shouldly;

namespace MyTelegram.Messenger.Tests.Track2;

public sealed class ForumTopicsTrack2Tests
{
    private const long ChannelIdValue = 800_000_900_001;
    private const long UserId = 40_001;

    private static T Unwrap<T>(IObject? obj) where T : class =>
        (obj is TRpcResult rpc ? rpc.Result : obj).ShouldBeOfType<T>();

    private static IRequestInput MakeInput(long userId = UserId)
    {
        var mock = new Mock<IRequestInput>(MockBehavior.Loose);
        mock.SetupGet(x => x.UserId).Returns(userId);
        mock.SetupGet(x => x.AuthKeyId).Returns(200L);
        mock.SetupGet(x => x.PermAuthKeyId).Returns(200L);
        mock.SetupGet(x => x.Layer).Returns(237);
        mock.SetupGet(x => x.ReqMsgId).Returns(777L);
        return mock.Object;
    }

    [Fact]
    public async Task All7CanonicalMessagesForumTopicHandlers_DelegateToForumTopicService()
    {
        var svc = new Mock<IForumTopicService>();
        var botForums = Mock.Of<MyTelegram.Messenger.Services.Bots.IBotForumService>();
        svc.Setup(x => x.ResolvePeerToChannelIdAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputPeer>()))
            .ReturnsAsync(ChannelIdValue);
        svc.Setup(x => x.CreateForumTopicAsync(It.IsAny<IRequestInput>(), ChannelIdValue, "News", 0x6FB9F0, null, 111L, null, false))
            .ReturnsAsync(new TUpdates { Updates = [], Chats = [], Users = [], Date = 1 });
        svc.Setup(x => x.EditForumTopicAsync(It.IsAny<IRequestInput>(), ChannelIdValue, 10, "Renamed", null, true, null))
            .ReturnsAsync(new TUpdates { Updates = [], Chats = [], Users = [], Date = 1 });
        svc.Setup(x => x.GetForumTopicsAsync(It.IsAny<IRequestInput>(), ChannelIdValue, "q", 0, 0, 0, 20))
            .ReturnsAsync(new TForumTopics { Count = 1, Topics = [], Messages = [], Chats = [], Users = [], Pts = 42 });
        svc.Setup(x => x.GetForumTopicsByIdAsync(It.IsAny<IRequestInput>(), ChannelIdValue, It.IsAny<IEnumerable<int>>()))
            .ReturnsAsync(new TForumTopics { Count = 1, Topics = [], Messages = [], Chats = [], Users = [], Pts = 42 });
        svc.Setup(x => x.DeleteTopicHistoryAsync(It.IsAny<IRequestInput>(), ChannelIdValue, 10))
            .ReturnsAsync(new TAffectedHistory { Pts = 43, PtsCount = 1, Offset = 0 });
        svc.Setup(x => x.UpdatePinnedForumTopicAsync(It.IsAny<IRequestInput>(), ChannelIdValue, 10, true))
            .ReturnsAsync(new TUpdates { Updates = [], Chats = [], Users = [], Date = 1 });
        svc.Setup(x => x.ReorderPinnedForumTopicsAsync(It.IsAny<IRequestInput>(), ChannelIdValue, It.IsAny<IList<int>>(), true))
            .ReturnsAsync(new TUpdates { Updates = [], Chats = [], Users = [], Date = 1 });

        var peer = new TInputPeerChannel { ChannelId = ChannelIdValue, AccessHash = 1 };

        Unwrap<TUpdates>(await new MyTelegram.Messenger.Handlers.LatestLayer.Messages.CreateForumTopicHandler(svc.Object, botForums)
            .HandleAsync(MakeInput(), new MyTelegram.Schema.Messages.RequestCreateForumTopic { Peer = peer, Title = "News", IconColor = 0x6FB9F0, RandomId = 111L }));

        Unwrap<TUpdates>(await new MyTelegram.Messenger.Handlers.LatestLayer.Messages.EditForumTopicHandler(svc.Object, botForums)
            .HandleAsync(MakeInput(), new MyTelegram.Schema.Messages.RequestEditForumTopic { Peer = peer, TopicId = 10, Title = "Renamed", Closed = true }));

        var topics = Unwrap<TForumTopics>(await new MyTelegram.Messenger.Handlers.LatestLayer.Messages.GetForumTopicsHandler(svc.Object, botForums)
            .HandleAsync(MakeInput(), new MyTelegram.Schema.Messages.RequestGetForumTopics { Peer = peer, Q = "q", Limit = 20 }));
        topics.Pts.ShouldBe(42);

        var byId = Unwrap<TForumTopics>(await new MyTelegram.Messenger.Handlers.LatestLayer.Messages.GetForumTopicsByIDHandler(svc.Object, botForums)
            .HandleAsync(MakeInput(), new MyTelegram.Schema.Messages.RequestGetForumTopicsByID { Peer = peer, Topics = [10] }));
        byId.Pts.ShouldBe(42);

        var deleted = Unwrap<TAffectedHistory>(await new MyTelegram.Messenger.Handlers.LatestLayer.Messages.DeleteTopicHistoryHandler(svc.Object, botForums)
            .HandleAsync(MakeInput(), new MyTelegram.Schema.Messages.RequestDeleteTopicHistory { Peer = peer, TopMsgId = 10 }));
        deleted.Pts.ShouldBe(43);

        Unwrap<TUpdates>(await new MyTelegram.Messenger.Handlers.LatestLayer.Messages.UpdatePinnedForumTopicHandler(svc.Object)
            .HandleAsync(MakeInput(), new MyTelegram.Schema.Messages.RequestUpdatePinnedForumTopic { Peer = peer, TopicId = 10, Pinned = true }));

        Unwrap<TUpdates>(await new MyTelegram.Messenger.Handlers.LatestLayer.Messages.ReorderPinnedForumTopicsHandler(svc.Object)
            .HandleAsync(MakeInput(), new MyTelegram.Schema.Messages.RequestReorderPinnedForumTopics { Peer = peer, Order = [10, 1], Force = true }));
    }

    [RequiresMongoDbFact]
    public async Task ClosedTopic_AllowsManagersAndCreatorsButRejectsOtherMembers()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const int topicId = 42;
        const long owner = UserId + 1, author = UserId + 2, manager = UserId + 3, admin = UserId + 4;
        await mongo.Database.GetCollection<BsonDocument>("forum_topics").InsertOneAsync(new BsonDocument
        {
            ["ChannelId"] = ChannelIdValue, ["TopicId"] = topicId, ["CreatorId"] = author, ["Closed"] = true
        });
        var channel = new Mock<IChannelReadModel>();
        channel.SetupGet(c => c.ChannelId).Returns(ChannelIdValue);
        channel.SetupGet(c => c.Forum).Returns(true);
        channel.SetupGet(c => c.CreatorId).Returns(owner);
        channel.SetupGet(c => c.AdminList).Returns(new List<ChatAdmin>
        {
            new(owner, false, manager, new ChatAdminRights { ManageTopics = true }, ""),
            new(owner, false, admin, new ChatAdminRights(), "")
        });

        Task<int?> Resolve(long id) => ForumTopicHelper.ResolveTopicForSendAsync(mongo.Database,
            Mock.Of<IQueryProcessor>(), channel.Object, new TInputReplyToMessage { ReplyToMsgId = topicId }, id);

        foreach (var id in new[] { owner, author, manager })
            (await Resolve(id)).ShouldBe(topicId);

        foreach (var id in new[] { UserId, admin })
        {
            var error = await Should.ThrowAsync<RpcException>(() => Resolve(id));
            error.RpcError.Message.ShouldBe("TOPIC_CLOSED");
        }
    }

    [RequiresMongoDbFact]
    public async Task ForumTopicService_PopulatesMessagesChatsUsersPtsAndUnreadCounters_DeletesViaEventFlow_AndPushesPins()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;

        await db.GetCollection<BsonDocument>("forum_topics").InsertOneAsync(new BsonDocument
        {
            ["ChannelId"] = ChannelIdValue,
            ["TopicId"] = 10,
            ["Title"] = "General Announcements",
            ["IconColor"] = 0x6FB9F0,
            ["Date"] = 1700000000,
            ["CreatorId"] = UserId,
            ["TopMessage"] = 15,
            ["Pinned"] = false,
            ["PinnedOrder"] = 0,
            ["Closed"] = false,
            ["Hidden"] = false
        });

        await db.GetCollection<BsonDocument>("eventflow-messagereadmodel").InsertManyAsync(
        [
            new BsonDocument { ["_id"] = $"{ChannelIdValue}_10", ["OwnerPeerId"] = ChannelIdValue, ["MessageId"] = 10, ["TopMsgId"] = 10, ["SenderUserId"] = UserId, ["Date"] = 1700000000 },
            new BsonDocument { ["_id"] = $"{ChannelIdValue}_15", ["OwnerPeerId"] = ChannelIdValue, ["MessageId"] = 15, ["TopMsgId"] = 10, ["SenderUserId"] = UserId, ["Date"] = 1700000100 }
        ]);

        var ch = new Mock<IChannelReadModel>(MockBehavior.Loose);
        ch.SetupGet(c => c.ChannelId).Returns(ChannelIdValue);
        ch.SetupGet(c => c.Forum).Returns(true);
        ch.SetupGet(c => c.CreatorId).Returns(UserId);
        ch.SetupGet(c => c.Pts).Returns(88);

        var channelApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        channelApp.Setup(x => x.GetAsync(It.Is<long?>(id => id == ChannelIdValue))).ReturnsAsync(ch.Object);
        channelApp.Setup(x => x.SendRpcErrorIfNoReadAccessAsync(It.IsAny<IRequestInput>(), ch.Object)).ReturnsAsync(false);

        var msgReadModel = new Mock<IMessageReadModel>(MockBehavior.Loose);
        msgReadModel.SetupGet(m => m.MessageId).Returns(15);
        msgReadModel.SetupGet(m => m.OwnerPeerId).Returns(ChannelIdValue);
        msgReadModel.SetupGet(m => m.SenderUserId).Returns(UserId);
        msgReadModel.SetupGet(m => m.TopMsgId).Returns(10);

        var qp = new Mock<IQueryProcessor>(MockBehavior.Loose);
        qp.Setup(x => x.ProcessAsync(It.IsAny<GetMessagesByOwnerAndMessageIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([msgReadModel.Object]);
        qp.Setup(x => x.ProcessAsync(It.Is<GetReactionReadDatesQuery>(query => query.UserId == UserId),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(ReactionReadDates.Empty);
        msgReadModel.SetupGet(m => m.RecentReactions2).Returns(
        [
            new MessagePeerReaction
            {
                PeerId = new Peer(PeerType.User, UserId + 1), SenderUserId = UserId + 1, Date = 1,
                Reaction = new TReactionEmoji { Emoticon = "❤" }
            }
        ]);
        qp.Setup(x => x.ProcessAsync(It.IsAny<GetMessagesWithUnreadReactionsQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([msgReadModel.Object]);
        qp.Setup(x => x.ProcessAsync(It.IsAny<GetPollMessagesQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IMessageReadModel>());
        qp.Setup(x => x.ProcessAsync(It.IsAny<GetDraftListByPeerQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IDraftReadModel>());

        var threadReadState = new Mock<IThreadReadStateService>(MockBehavior.Loose);
        var stateDoc = new ThreadReadStateDocument
        {
            UserId = UserId,
            ChannelId = ChannelIdValue,
            TopMsgId = 10,
            ReadInboxMaxId = 12,
            ReadOutboxMaxId = 12
        };
        threadReadState.Setup(x => x.GetManyAsync(UserId, It.IsAny<IReadOnlyCollection<(long, int)>>()))
            .ReturnsAsync(new Dictionary<string, ThreadReadStateDocument> { [IThreadReadStateService.Key(ChannelIdValue, 10)] = stateDoc });
        threadReadState.Setup(x => x.GetUnreadCountAsync(ChannelIdValue, 10, 12, UserId))
            .ReturnsAsync(1);

        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var idGen = new Mock<IIdGenerator>(MockBehavior.Loose);
        idGen.Setup(x => x.NextIdAsync(IdType.Pts, ChannelIdValue, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(89);
        idGen.Setup(x => x.NextLongIdAsync(IdType.GlobalSeqNo, It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(500L);

        var ptsHelper = new Mock<IPtsHelper>(MockBehavior.Loose);
        ptsHelper.Setup(x => x.GetCachedPts(ChannelIdValue)).Returns(88);

        var msgConverter = new Mock<IMessageConverterService>(MockBehavior.Loose);
        msgConverter.Setup(x => x.ToMessageList(It.IsAny<long>(), It.IsAny<IReadOnlyCollection<IMessageReadModel>>(), It.IsAny<IReadOnlyCollection<IPollReadModel>>(), It.IsAny<IReadOnlyCollection<IPollAnswerVoterReadModel>>(), It.IsAny<IReadOnlyCollection<IUserReactionReadModel>>()))
            .Returns([new TMessage { Id = 15, PeerId = new TPeerChannel { ChannelId = ChannelIdValue }, Message = "hi", Date = 1700000100 }]);

        var chatConverter = new Mock<IChatConverterService>(MockBehavior.Loose);
        chatConverter.Setup(x => x.GetChannelAsync(It.IsAny<IRequestInput>(), ChannelIdValue, It.IsAny<bool>(), It.IsAny<bool?>(), It.IsAny<bool>()))
            .ReturnsAsync(new TChannel { Id = ChannelIdValue, Title = "Forum" });
        chatConverter.Setup(x => x.GetChannelListAsync(It.IsAny<IRequestInput>(), It.IsAny<List<long>>(), It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>>()))
            .ReturnsAsync([new TChannel { Id = ChannelIdValue, Title = "Forum" }]);

        var userConverter = new Mock<IUserConverterService>(MockBehavior.Loose);
        userConverter.Setup(x => x.GetUserListAsync(It.IsAny<IRequestInput>(), It.IsAny<List<long>>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .ReturnsAsync([new TUser { Id = UserId, FirstName = "Owner" }]);

        var pushedUpdates = new List<(Peer Peer, IObject Data)>();
        var sender = new Mock<IObjectMessageSender>(MockBehavior.Loose);
        sender.Setup(x => x.PushMessageToPeerAsync(It.IsAny<Peer>(), It.IsAny<TUpdates>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()))
            .Callback((Peer p, TUpdates u, long? _, long? _, long? _, long? _, int _, int? _, long _, PushData? _, List<long>? _) => pushedUpdates.Add((p, u)))
            .Returns(Task.CompletedTask);

        var adminChecker = new Mock<IChannelAdminRightsChecker>(MockBehavior.Loose);
        adminChecker.Setup(x => x.HasChatAdminRightAsync(ChannelIdValue, UserId, It.IsAny<Func<ChatAdminRights, bool>>()))
            .ReturnsAsync(true);

        var service = new ForumTopicService(
            db,
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(),
            channelApp.Object,
            adminChecker.Object,
            Mock.Of<IMessageAppService>(),
            qp.Object,
            commandBus.Object,
            idGen.Object,
            ptsHelper.Object,
            threadReadState.Object,
            Mock.Of<IMentionReadStateService>(),
            Mock.Of<IMentionCleanupService>(),
            Mock.Of<IDraftConverterService>(),
            msgConverter.Object,
            chatConverter.Object,
            userConverter.Object,
            sender.Object);

        var forumTopics = (TForumTopics)await service.GetForumTopicsAsync(MakeInput(), ChannelIdValue, null, 0, 0, 0, 20);
        forumTopics.Pts.ShouldBe(88);
        forumTopics.Messages.Count.ShouldBe(1);
        forumTopics.Chats.Count.ShouldBe(1);
        forumTopics.Users.Count.ShouldBe(1);
        var topic = forumTopics.Topics.OfType<TForumTopic>().Single();
        topic.Id.ShouldBe(10);
        topic.TopMessage.ShouldBe(15);
        topic.ReadInboxMaxId.ShouldBe(12);
        topic.ReadOutboxMaxId.ShouldBe(12);
        topic.UnreadCount.ShouldBe(1);
        topic.UnreadReactionsCount.ShouldBe(1);

        var pinUpdates = (TUpdates)await service.UpdatePinnedForumTopicAsync(MakeInput(), ChannelIdValue, 10, true);
        pinUpdates.Updates.OfType<TUpdatePinnedForumTopic>().Single().Pinned.ShouldBeTrue();
        pushedUpdates.ShouldContain(x => x.Peer.PeerType == PeerType.Channel && x.Peer.PeerId == ChannelIdValue && ((TUpdates)x.Data).Updates.OfType<TUpdatePinnedForumTopic>().Any());

        var aff = (TAffectedHistory)await service.DeleteTopicHistoryAsync(MakeInput(), ChannelIdValue, 10);
        aff.Pts.ShouldBe(89);
        aff.PtsCount.ShouldBe(2);
        commandBus.Verify(x => x.PublishAsync(It.IsAny<DeleteChannelMessageCommand>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        commandBus.Verify(x => x.PublishAsync(It.IsAny<CreateUpdatesCommand>(), It.IsAny<CancellationToken>()), Times.Once);
        commandBus.Verify(x => x.PublishAsync(It.IsAny<UpdatePtsCommand>(), It.IsAny<CancellationToken>()), Times.Once);
        pushedUpdates.ShouldContain(x => x.Peer.PeerType == PeerType.Channel && x.Peer.PeerId == ChannelIdValue && ((TUpdates)x.Data).Updates.OfType<TUpdateDeleteChannelMessages>().Any());
    }
}
