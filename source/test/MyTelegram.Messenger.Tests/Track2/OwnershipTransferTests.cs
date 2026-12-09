using EventFlow;
using EventFlow.Queries;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Channel;
using MyTelegram.Domain.Shared;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Channels;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Channels;
using MyTelegram.Schema.Messages;
using MyTelegram.Services.Services;
using Shouldly;

namespace MyTelegram.Messenger.Tests.Track2;

public sealed class OwnershipTransferTests
{
    private const long ChannelIdValue = 800_000_700_001;
    private const long OwnerId = 20_001;
    private const long TargetId = 20_002;
    private const long OtherId = 20_003;

    private static T Unwrap<T>(IObject? obj) where T : class =>
        (obj is TRpcResult rpc ? rpc.Result : obj).ShouldBeOfType<T>();

    private static IRequestInput MakeInput(long userId = OwnerId)
    {
        var mock = new Mock<IRequestInput>(MockBehavior.Loose);
        mock.SetupGet(x => x.UserId).Returns(userId);
        mock.SetupGet(x => x.AuthKeyId).Returns(100L);
        mock.SetupGet(x => x.PermAuthKeyId).Returns(100L);
        mock.SetupGet(x => x.Layer).Returns(224);
        mock.SetupGet(x => x.ReqMsgId).Returns(12345L);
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

    private static Mock<IChannelReadModel> MakeChannel(
        long creatorId = OwnerId,
        bool isDeleted = false,
        bool isMonoforum = false,
        string? username = null)
    {
        var ch = new Mock<IChannelReadModel>(MockBehavior.Loose);
        ch.SetupGet(c => c.ChannelId).Returns(ChannelIdValue);
        ch.SetupGet(c => c.CreatorId).Returns(creatorId);
        ch.SetupGet(c => c.IsDeleted).Returns(isDeleted);
        ch.SetupGet(c => c.IsMonoforum).Returns(isMonoforum);
        ch.SetupGet(c => c.UserName).Returns(username);
        ch.SetupGet(c => c.Broadcast).Returns(false);
        ch.SetupGet(c => c.Title).Returns("Test Group");
        ch.SetupGet(c => c.AdminList).Returns([]);
        return ch;
    }

    private static Mock<IUserReadModel> MakeUser(long userId = TargetId, bool isDeleted = false, bool bot = false)
    {
        var u = new Mock<IUserReadModel>(MockBehavior.Loose);
        u.SetupGet(x => x.UserId).Returns(userId);
        u.SetupGet(x => x.IsDeleted).Returns(isDeleted);
        u.SetupGet(x => x.Bot).Returns(bot);
        u.SetupGet(x => x.FirstName).Returns("Target");
        return u;
    }

    private static Mock<IChannelMemberReadModel> MakeMember(long userId = TargetId, bool left = false, bool kicked = false)
    {
        var m = new Mock<IChannelMemberReadModel>(MockBehavior.Loose);
        m.SetupGet(x => x.ChannelId).Returns(ChannelIdValue);
        m.SetupGet(x => x.UserId).Returns(userId);
        m.SetupGet(x => x.Left).Returns(left);
        m.SetupGet(x => x.Kicked).Returns(kicked);
        return m;
    }

    private static (ChatOwnershipTransferService Service, Mock<ICommandBus> CommandBus, Mock<IEventBus> EventBus, Mock<IChannelAppService> ChannelApp, Mock<IObjectMessageSender> Sender, Mock<ITwoFactorService> TwoFactor, Mock<IQueryProcessor> QueryProcessor, Mock<IPremiumLimitGuard> LimitGuard)
        CreateService(
            IChannelReadModel? channel = null,
            IUserReadModel? targetUser = null,
            IChannelMemberReadModel? targetMember = null,
            bool has2Fa = true,
            bool srpValid = true,
            bool exceedPublicLimit = false)
    {
        var resolvedChannel = channel ?? MakeChannel().Object;
        var resolvedTarget = targetUser ?? MakeUser().Object;

        var channelApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        channelApp.Setup(x => x.GetAsync(It.Is<long?>(id => id == ChannelIdValue))).ReturnsAsync(resolvedChannel);
        channelApp.Setup(x => x.GetAsync(ChannelIdValue)).ReturnsAsync(resolvedChannel);

        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);
        userApp.Setup(x => x.GetAsync(It.Is<long?>(id => id == TargetId))).ReturnsAsync(resolvedTarget);
        userApp.Setup(x => x.GetAsync(TargetId)).ReturnsAsync(resolvedTarget);

        var queryProcessor = new Mock<IQueryProcessor>(MockBehavior.Loose);
        queryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetChannelMemberByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(targetMember);

        var limitGuard = new Mock<IPremiumLimitGuard>(MockBehavior.Loose);
        if (exceedPublicLimit)
        {
            limitGuard.Setup(x => x.EnsureCanOwnPublicChannelAsync(TargetId))
                .Returns(Task.FromException(new RpcException(RpcErrors.RpcErrors400.ChannelsAdminPublicTooMuch)));
        }

        var twoFactor = new Mock<ITwoFactorService>(MockBehavior.Loose);
        twoFactor.Setup(x => x.GetPasswordAsync(OwnerId))
            .ReturnsAsync(has2Fa ? new UserPasswordDocument { PasswordHash = [1, 2, 3] } : null);
        twoFactor.Setup(x => x.VerifySrpAsync(OwnerId, It.IsAny<long>(), It.IsAny<byte[]>(), It.IsAny<byte[]>()))
            .ReturnsAsync(srpValid);

        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var eventBus = new Mock<IEventBus>(MockBehavior.Loose);
        var sender = new Mock<IObjectMessageSender>(MockBehavior.Loose);

        var chatConverter = new Mock<IChatConverterService>(MockBehavior.Loose);
        chatConverter.Setup(x => x.GetChannelAsync(It.IsAny<IRequestInput>(), ChannelIdValue, It.IsAny<bool>(), It.IsAny<bool?>(), It.IsAny<int>()))
            .ReturnsAsync(new TChannel { Id = ChannelIdValue, Title = "Test Group" });

        var userConverter = new Mock<IUserConverterService>(MockBehavior.Loose);
        userConverter.Setup(x => x.GetUserAsync(It.IsAny<IRequestInput>(), It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()))
            .ReturnsAsync((IRequestInput _, long uid, bool _, bool _, int _) => new TUser { Id = uid, FirstName = $"User{uid}" });
        userConverter.Setup(x => x.GetUserListAsync(It.IsAny<IRequestInput>(), It.IsAny<List<long>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()))
            .ReturnsAsync((IRequestInput _, List<long> ids, bool _, bool _, int _) => ids.Select(id => (ILayeredUser)new TUser { Id = id, FirstName = $"User{id}" }).ToList());

        var service = new ChatOwnershipTransferService(
            channelApp.Object,
            userApp.Object,
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(),
            queryProcessor.Object,
            limitGuard.Object,
            twoFactor.Object,
            commandBus.Object,
            eventBus.Object,
            chatConverter.Object,
            userConverter.Object,
            sender.Object,
            MockMongo());

        return (service, commandBus, eventBus, channelApp, sender, twoFactor, queryProcessor, limitGuard);
    }

    private static TInputCheckPasswordSRP ValidPassword() => new()
    {
        SrpId = 1,
        A = new byte[] { 1, 2, 3 },
        M1 = new byte[] { 4, 5, 6 }
    };

    [Fact]
    public async Task TransferOwnership_RejectsNonCreator_Monoforum_Self_Deleted_Bot_NonParticipant()
    {
        var (s1, _, _, _, _, _, _, _) = CreateService(channel: MakeChannel(creatorId: OtherId).Object, targetMember: MakeMember().Object);
        var ex1 = await Should.ThrowAsync<RpcException>(() =>
            s1.TransferOwnershipAsync(MakeInput(OwnerId), ChannelIdValue, new TInputUser { UserId = TargetId, AccessHash = 1 }, ValidPassword()));
        ex1.RpcError.Message.ShouldBe("CHAT_ADMIN_REQUIRED");

        var (s2, _, _, _, _, _, _, _) = CreateService(channel: MakeChannel(isMonoforum: true).Object, targetMember: MakeMember().Object);
        var ex2 = await Should.ThrowAsync<RpcException>(() =>
            s2.TransferOwnershipAsync(MakeInput(OwnerId), ChannelIdValue, new TInputUser { UserId = TargetId, AccessHash = 1 }, ValidPassword()));
        ex2.RpcError.Message.ShouldBe("CHANNEL_MONOFORUM_UNSUPPORTED");

        var (s3, _, _, _, _, _, _, _) = CreateService(targetMember: MakeMember(OwnerId).Object);
        var ex3 = await Should.ThrowAsync<RpcException>(() =>
            s3.TransferOwnershipAsync(MakeInput(OwnerId), ChannelIdValue, new TInputUserSelf(), ValidPassword()));
        ex3.RpcError.Message.ShouldBe("CHAT_NOT_MODIFIED");

        var (s4, _, _, _, _, _, _, _) = CreateService(targetUser: MakeUser(isDeleted: true).Object, targetMember: MakeMember().Object);
        var ex4 = await Should.ThrowAsync<RpcException>(() =>
            s4.TransferOwnershipAsync(MakeInput(OwnerId), ChannelIdValue, new TInputUser { UserId = TargetId, AccessHash = 1 }, ValidPassword()));
        ex4.RpcError.Message.ShouldBe("INPUT_USER_DEACTIVATED");

        var (s5, _, _, _, _, _, _, _) = CreateService(targetUser: MakeUser(bot: true).Object, targetMember: MakeMember().Object);
        var ex5 = await Should.ThrowAsync<RpcException>(() =>
            s5.TransferOwnershipAsync(MakeInput(OwnerId), ChannelIdValue, new TInputUser { UserId = TargetId, AccessHash = 1 }, ValidPassword()));
        ex5.RpcError.Message.ShouldBe("USER_ID_INVALID");

        var (s6, _, _, _, _, _, _, _) = CreateService(targetMember: MakeMember(left: true).Object);
        var ex6 = await Should.ThrowAsync<RpcException>(() =>
            s6.TransferOwnershipAsync(MakeInput(OwnerId), ChannelIdValue, new TInputUser { UserId = TargetId, AccessHash = 1 }, ValidPassword()));
        ex6.RpcError.Message.ShouldBe("USER_NOT_PARTICIPANT");
    }

    [Fact]
    public async Task TransferOwnership_RejectsPublicChannelLimit_Missing2FA_AndBadSrp()
    {
        var (s1, _, _, _, _, _, _, _) = CreateService(
            channel: MakeChannel(username: "publicgroup").Object,
            targetMember: MakeMember().Object,
            exceedPublicLimit: true);
        var ex1 = await Should.ThrowAsync<RpcException>(() =>
            s1.TransferOwnershipAsync(MakeInput(OwnerId), ChannelIdValue, new TInputUser { UserId = TargetId, AccessHash = 1 }, ValidPassword()));
        ex1.RpcError.Message.ShouldBe("CHANNELS_ADMIN_PUBLIC_TOO_MUCH");

        var (s2, _, _, _, _, _, _, _) = CreateService(targetMember: MakeMember().Object, has2Fa: false);
        var ex2 = await Should.ThrowAsync<RpcException>(() =>
            s2.TransferOwnershipAsync(MakeInput(OwnerId), ChannelIdValue, new TInputUser { UserId = TargetId, AccessHash = 1 }, ValidPassword()));
        ex2.RpcError.Message.ShouldBe("PASSWORD_MISSING");

        var (s3, _, _, _, _, _, _, _) = CreateService(targetMember: MakeMember().Object, has2Fa: true, srpValid: false);
        var ex3 = await Should.ThrowAsync<RpcException>(() =>
            s3.TransferOwnershipAsync(MakeInput(OwnerId), ChannelIdValue, new TInputUser { UserId = TargetId, AccessHash = 1 }, ValidPassword()));
        ex3.RpcError.Message.ShouldBe("PASSWORD_HASH_INVALID");
    }

    [Fact]
    public async Task TransferOwnership_Success_PublishesCommands_InvalidatesCache_AndPushesUpdates()
    {
        var (service, commandBus, eventBus, channelApp, sender, _, _, _) = CreateService(targetMember: MakeMember().Object);

        var result = await service.TransferOwnershipAsync(
            MakeInput(OwnerId),
            ChannelIdValue,
            new TInputUser { UserId = TargetId, AccessHash = 1 },
            ValidPassword());

        var updates = result.ShouldBeOfType<TUpdates>();
        updates.Updates.OfType<TUpdateChannel>().ShouldContain(u => u.ChannelId == ChannelIdValue);
        updates.Chats.ShouldNotBeEmpty();
        updates.Users.Count.ShouldBe(2);

        commandBus.Verify(x => x.PublishAsync(
            It.Is<EditChannelCreatorCommand>(c => c.NewCreatorUserId == TargetId),
            It.IsAny<CancellationToken>()), Times.Once);
        commandBus.Verify(x => x.PublishAsync(
            It.Is<EditChannelAdminCommand2>(c => c.UserId == TargetId),
            It.IsAny<CancellationToken>()), Times.Once);
        channelApp.Verify(x => x.InvalidateCache(ChannelIdValue), Times.Once);
        eventBus.Verify(x => x.PublishAsync(It.Is<ChannelCacheInvalidatedEvent>(e => e.ChannelId == ChannelIdValue)), Times.Once);
        sender.Verify(x => x.PushMessageToPeerAsync(
            It.Is<Peer>(p => p.PeerType == PeerType.Channel && p.PeerId == ChannelIdValue),
            It.IsAny<TUpdates>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()), Times.Once);
    }

    [Fact]
    public async Task GetFutureCreatorAfterLeave_AndAll4Handlers_DelegateCleanly()
    {
        var (service, _, _, _, _, _, queryProcessor, _) = CreateService(targetMember: MakeMember().Object);
        queryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetFutureCreatorAfterLeaveQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(TargetId);

        var user = await service.GetFutureCreatorAfterLeaveAsync(MakeInput(OwnerId), ChannelIdValue);
        user.ShouldBeOfType<TUser>().Id.ShouldBe(TargetId);

        queryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetFutureCreatorAfterLeaveQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long?)null);
        var emptyUser = await service.GetFutureCreatorAfterLeaveAsync(MakeInput(OwnerId), ChannelIdValue);
        emptyUser.ShouldBeOfType<TUserEmpty>();

        var mockTransfer = new Mock<IChatOwnershipTransferService>();
        mockTransfer.Setup(x => x.TransferOwnershipAsync(It.IsAny<IRequestInput>(), ChannelIdValue, It.IsAny<IInputUser>(), It.IsAny<IInputCheckPasswordSRP>()))
            .ReturnsAsync(new TUpdates { Updates = [], Chats = [], Users = [], Date = 1 });
        mockTransfer.Setup(x => x.GetFutureCreatorAfterLeaveAsync(It.IsAny<IRequestInput>(), ChannelIdValue))
            .ReturnsAsync(new TUser { Id = TargetId });
        mockTransfer.Setup(x => x.ResolvePeerToChannelIdAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputPeer>()))
            .ReturnsAsync(ChannelIdValue);

        var resolver = new Mock<IChannelInputResolver>();
        resolver.Setup(x => x.ResolveChannelIdAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputChannel>()))
            .ReturnsAsync(ChannelIdValue);

        var chEdit = new EditCreatorHandler(resolver.Object, mockTransfer.Object);
        Unwrap<TUpdates>(await chEdit.HandleAsync(MakeInput(), new RequestEditCreator
        {
            Channel = new TInputChannel { ChannelId = ChannelIdValue, AccessHash = 1 },
            UserId = new TInputUser { UserId = TargetId, AccessHash = 1 },
            Password = ValidPassword()
        }));

        var chFuture = new GetFutureCreatorAfterLeaveHandler(resolver.Object, mockTransfer.Object);
        Unwrap<TUser>(await chFuture.HandleAsync(MakeInput(), new RequestGetFutureCreatorAfterLeave
        {
            Channel = new TInputChannel { ChannelId = ChannelIdValue, AccessHash = 1 }
        })).Id.ShouldBe(TargetId);

        var msgEdit = new EditChatCreatorHandler(mockTransfer.Object);
        Unwrap<TUpdates>(await msgEdit.HandleAsync(MakeInput(), new RequestEditChatCreator
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelIdValue, AccessHash = 1 },
            UserId = new TInputUser { UserId = TargetId, AccessHash = 1 },
            Password = ValidPassword()
        }));

        var msgFuture = new GetFutureChatCreatorAfterLeaveHandler(mockTransfer.Object);
        Unwrap<TUser>(await msgFuture.HandleAsync(MakeInput(), new RequestGetFutureChatCreatorAfterLeave
        {
            Peer = new TInputPeerChat { ChatId = ChannelIdValue }
        })).Id.ShouldBe(TargetId);
    }
}
