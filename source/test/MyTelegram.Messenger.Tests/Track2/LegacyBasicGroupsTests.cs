using EventFlow;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Channel;
using MyTelegram.Domain.Aggregates.Temp;
using MyTelegram.Domain.Shared;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Channels;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Themes;
using MyTelegram.Messenger.Services.Translation;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Messages;
using MyTelegram.Services.Services;
using Shouldly;

namespace MyTelegram.Messenger.Tests.Track2;

public sealed class LegacyBasicGroupsTests
{
    private const long ChatId = 800_000_600_001;
    private const long OwnerId = 60_001;
    private const long MemberId = 60_002;

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task LeaveChannel_NotifiesGroupButNotMonoforum(bool isMonoforum, bool notify)
    {
        var input = MakeInput(MemberId);
        var channel = new TInputChannel { ChannelId = ChatId };
        var resolver = new Mock<IChannelInputResolver>();
        resolver.Setup(x => x.ResolveChannelIdAsync(input, channel)).ReturnsAsync(ChatId);
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(x => x.ProcessAsync(It.IsAny<GetChannelByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IChannelReadModel>(c => c.IsMonoforum == isMonoforum));
        var bus = new Mock<ICommandBus>();
        var handler = new LeaveChannelHandler(resolver.Object, queries.Object, bus.Object, MockMongo());

        await handler.HandleAsync(input, new MyTelegram.Schema.Channels.RequestLeaveChannel { Channel = channel });

        bus.Verify(x => x.PublishAsync(It.Is<LeaveChannelCommand>(c =>
            c.MemberUserId == MemberId && c.NotifyOtherParticipants == notify), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static T Unwrap<T>(IObject? obj) where T : class =>
        (obj is TRpcResult rpc ? rpc.Result : obj).ShouldBeOfType<T>();

    private static IRequestInput MakeInput(long userId = OwnerId)
    {
        var mock = new Mock<IRequestInput>(MockBehavior.Loose);
        mock.SetupGet(x => x.UserId).Returns(userId);
        mock.SetupGet(x => x.AuthKeyId).Returns(400L);
        mock.SetupGet(x => x.PermAuthKeyId).Returns(400L);
        mock.SetupGet(x => x.Layer).Returns(237);
        mock.SetupGet(x => x.ReqMsgId).Returns(999L);
        return mock.Object;
    }

    private static Mock<IChannelReadModel> MakeChat(long creatorId = OwnerId, bool isDeleted = false, string title = "Legacy Group", long? photoId = 123L)
    {
        var ch = new Mock<IChannelReadModel>(MockBehavior.Loose);
        ch.SetupGet(c => c.ChannelId).Returns(ChatId);
        ch.SetupGet(c => c.CreatorId).Returns(creatorId);
        ch.SetupGet(c => c.IsDeleted).Returns(isDeleted);
        ch.SetupGet(c => c.Title).Returns(title);
        ch.SetupGet(c => c.PhotoId).Returns(photoId);
        ch.SetupGet(c => c.AdminList).Returns([]);
        return ch;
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
    public async Task DeleteChatHandler_ValidatesOwner_DeletesWithDetachedReqMsgId_AndCleansUp()
    {
        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var adminChecker = new Mock<IChannelAdminRightsChecker>(MockBehavior.Loose);
        var channelApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        channelApp.Setup(x => x.GetAsync(It.Is<long?>(id => id == ChatId))).ReturnsAsync(MakeChat().Object);
        var cleanup = new Mock<IChannelDeletionCleanupService>(MockBehavior.Loose);
        var eventBus = new Mock<IEventBus>(MockBehavior.Loose);

        var handler = new DeleteChatHandler(
            commandBus.Object,
            adminChecker.Object,
            channelApp.Object,
            cleanup.Object,
            eventBus.Object,
            NullLogger<DeleteChatHandler>.Instance);

        Unwrap<TBoolTrue>(await handler.HandleAsync(MakeInput(), new RequestDeleteChat { ChatId = ChatId }));

        adminChecker.Verify(x => x.ThrowIfNotChannelOwnerAsync(ChatId, OwnerId), Times.Once);
        commandBus.Verify(x => x.PublishAsync(
            It.Is<DeleteChannelCommand>(c => c.RequestInfo.ReqMsgId == 0),
            It.IsAny<CancellationToken>()), Times.Once);
        cleanup.Verify(x => x.CleanupDeletedChannelAsync(ChatId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DeleteChatUserHandler_HandlesSelfLeave_AdminKickWithRevoke_AndRejectsKickingCreator()
    {
        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var qp = new Mock<IQueryProcessor>(MockBehavior.Loose);
        var channelApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        channelApp.Setup(x => x.GetAsync(It.Is<long?>(id => id == ChatId))).ReturnsAsync(MakeChat().Object);
        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);
        var memberUser = new Mock<IUserReadModel>(MockBehavior.Loose);
        memberUser.SetupGet(u => u.UserId).Returns(MemberId);
        memberUser.SetupGet(u => u.IsDeleted).Returns(false);
        userApp.Setup(x => x.GetAsync(It.Is<long?>(id => id == MemberId))).ReturnsAsync(memberUser.Object);

        var activeMember = new Mock<IChannelMemberReadModel>(MockBehavior.Loose);
        activeMember.SetupGet(m => m.Left).Returns(false);
        activeMember.SetupGet(m => m.Kicked).Returns(false);
        qp.Setup(x => x.ProcessAsync(It.IsAny<GetChannelMemberByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(activeMember.Object);
        qp.Setup(x => x.ProcessAsync(It.IsAny<GetMessageIdListByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([10, 11]);
        qp.Setup(x => x.ProcessAsync(It.IsAny<GetTopMessageIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(9);

        var handler = new DeleteChatUserHandler(
            commandBus.Object,
            qp.Object,
            channelApp.Object,
            Mock.Of<IChannelAdminRightsChecker>(),
            userApp.Object,
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(),
            MockMongo());

        await handler.HandleAsync(MakeInput(MemberId), new RequestDeleteChatUser
        {
            ChatId = ChatId,
            UserId = new TInputUserSelf()
        });
        commandBus.Verify(x => x.PublishAsync(It.Is<LeaveChannelCommand>(c => c.MemberUserId == MemberId), It.IsAny<CancellationToken>()), Times.Once);

        await handler.HandleAsync(MakeInput(OwnerId), new RequestDeleteChatUser
        {
            ChatId = ChatId,
            UserId = new TInputUser { UserId = MemberId, AccessHash = 1 },
            RevokeHistory = true
        });
        commandBus.Verify(x => x.PublishAsync(It.Is<EditBannedCommand>(c => c.MemberUserId == MemberId && c.BannedRights.ViewMessages), It.IsAny<CancellationToken>()), Times.Once);
        commandBus.Verify(x => x.PublishAsync(It.Is<StartDeleteParticipantHistoryCommand>(c => c.RequestInfo.ReqMsgId == 0 && c.ChannelId == ChatId), It.IsAny<CancellationToken>()), Times.Once);

        var ownerUser = new Mock<IUserReadModel>(MockBehavior.Loose);
        ownerUser.SetupGet(u => u.UserId).Returns(OwnerId);
        ownerUser.SetupGet(u => u.IsDeleted).Returns(false);
        userApp.Setup(x => x.GetAsync(It.Is<long?>(id => id == OwnerId))).ReturnsAsync(ownerUser.Object);

        var exCreator = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(MakeInput(MemberId), new RequestDeleteChatUser
        {
            ChatId = ChatId,
            UserId = new TInputUser { UserId = OwnerId, AccessHash = 1 }
        }));
        exCreator.RpcError.Message.ShouldBe("CHAT_ADMIN_REQUIRED");
    }

    [Fact]
    public async Task EditChatTitle_EditChatPhoto_EditChatAbout_MigrateChat_GetFullChat_WorkWithoutNotImplemented()
    {
        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var channelApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        var chat = MakeChat();
        channelApp.Setup(x => x.GetAsync(It.Is<long?>(id => id == ChatId))).ReturnsAsync(chat.Object);
        channelApp.Setup(x => x.GetChannelFullAsync(ChatId)).ReturnsAsync(Mock.Of<IChannelFullReadModel>());

        var titleHandler = new EditChatTitleHandler(commandBus.Object, Mock.Of<IRandomHelper>(), channelApp.Object, Mock.Of<IChannelAdminRightsChecker>(), MockMongo());
        var exEmpty = await Should.ThrowAsync<RpcException>(() => titleHandler.HandleAsync(MakeInput(), new RequestEditChatTitle { ChatId = ChatId, Title = " " }));
        exEmpty.RpcError.Message.ShouldBe("CHAT_TITLE_EMPTY");

        await titleHandler.HandleAsync(MakeInput(), new RequestEditChatTitle { ChatId = ChatId, Title = "New Title" });
        commandBus.Verify(x => x.PublishAsync(It.Is<EditChannelTitleCommand>(c => c.Title == "New Title"), It.IsAny<CancellationToken>()), Times.Once);

        var mediaHelper = new Mock<IMediaHelper>(MockBehavior.Loose);
        mediaHelper.Setup(x => x.SavePhotoAsync(It.IsAny<long>(), It.IsAny<long>(), 0, false, 0, 0, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IVideoSize?>()))
            .ReturnsAsync(new SavePhotoResult(0, new TPhotoEmpty()));
        var photoHandler = new EditChatPhotoHandler(mediaHelper.Object, commandBus.Object, Mock.Of<IRandomHelper>(), channelApp.Object, Mock.Of<IChannelAdminRightsChecker>(), MockMongo(), Mock.Of<IFileReferenceHelper>());
        await photoHandler.HandleAsync(MakeInput(), new RequestEditChatPhoto { ChatId = ChatId, Photo = new TInputChatPhotoEmpty() });
        commandBus.Verify(x => x.PublishAsync(It.IsAny<EditChannelPhotoCommand>(), It.IsAny<CancellationToken>()), Times.Once);

        var aboutHandler = new EditChatAboutHandler(commandBus.Object, new PeerHelper(), channelApp.Object, Mock.Of<IChannelAdminRightsChecker>(), Mock.Of<IAccessHashHelper2>(), Mock.Of<IFromMessagePeerResolver>(), MockMongo());
        await aboutHandler.HandleAsync(MakeInput(), new RequestEditChatAbout { Peer = new TInputPeerChat { ChatId = ChatId }, About = "Updated description" });
        commandBus.Verify(x => x.PublishAsync(It.Is<EditChannelAboutCommand>(c => c.About == "Updated description"), It.IsAny<CancellationToken>()), Times.Once);

        var exPeer = await Should.ThrowAsync<RpcException>(() => aboutHandler.HandleAsync(MakeInput(), new RequestEditChatAbout { Peer = new TInputPeerUser { UserId = MemberId, AccessHash = 1 }, About = "x" }));
        exPeer.RpcError.Message.ShouldBe("PEER_ID_INVALID");

        var chatConverter = new Mock<IChatConverterService>(MockBehavior.Loose);
        chatConverter.Setup(x => x.GetChannelAsync(It.IsAny<IRequestInput>(), ChatId, false, false, It.IsAny<bool>()))
            .ReturnsAsync(new TChannel { Id = ChatId, Title = "Legacy Group", Megagroup = true });
        var migrateHandler = new MigrateChatHandler(channelApp.Object, chatConverter.Object);
        var migrated = Unwrap<TUpdates>(await migrateHandler.HandleAsync(MakeInput(OwnerId), new RequestMigrateChat { ChatId = ChatId }));
        migrated.Chats.OfType<TChannel>().Single().Id.ShouldBe(ChatId);

        var exMigrate = await Should.ThrowAsync<RpcException>(() => migrateHandler.HandleAsync(MakeInput(MemberId), new RequestMigrateChat { ChatId = ChatId }));
        exMigrate.RpcError.Message.ShouldBe("CHAT_ADMIN_REQUIRED");

        channelApp.Setup(x => x.GetAsync(It.Is<long?>(id => id == ChatId))).ReturnsAsync(MakeChat(isDeleted: true).Object);
        var fullChatHandler = new GetFullChatHandler(
            Mock.Of<IQueryProcessor>(),
            new PeerHelper(),
            chatConverter.Object,
            Mock.Of<IPhotoAppService>(),
            channelApp.Object,
            MockMongo(),
            Mock.Of<IPeerTranslationSettingsStore>(),
            Mock.Of<IPinnedMessageResolver>(),
            Mock.Of<IChatThemeService>(),
            new MyTelegram.Messenger.Services.Bots.GroupBotCommands(Mock.Of<IQueryProcessor>(), Mock.Of<IUserConverterService>(), MockMongo()), null!);

        var exFull = await Should.ThrowAsync<RpcException>(() => fullChatHandler.HandleAsync(MakeInput(), new RequestGetFullChat { ChatId = ChatId }));
        exFull.RpcError.Message.ShouldBe("CHAT_ID_INVALID");
    }
}
