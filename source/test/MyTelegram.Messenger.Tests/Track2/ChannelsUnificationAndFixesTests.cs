using EventFlow;
using EventFlow.Queries;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Channel;
using MyTelegram.Domain.Aggregates.Dialog;
using MyTelegram.Domain.Shared;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Channels;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Stickers;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Channels;
using MyTelegram.Services.Services;
using Shouldly;

namespace MyTelegram.Messenger.Tests.Track2;

public sealed class ChannelsUnificationAndFixesTests
{
    private const long ChannelIdValue = 800_000_800_001;
    private const long UserId = 30_001;

    private static T Unwrap<T>(IObject? obj) where T : class =>
        (obj is TRpcResult rpc ? rpc.Result : obj).ShouldBeOfType<T>();

    private static IRequestInput MakeInput(long userId = UserId)
    {
        var mock = new Mock<IRequestInput>(MockBehavior.Loose);
        mock.SetupGet(x => x.UserId).Returns(userId);
        mock.SetupGet(x => x.AuthKeyId).Returns(100L);
        mock.SetupGet(x => x.PermAuthKeyId).Returns(100L);
        mock.SetupGet(x => x.Layer).Returns(237);
        mock.SetupGet(x => x.ReqMsgId).Returns(555L);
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
    public async Task ChannelInputResolver_HandlesInputChannel_FromMessage_AndRejectsEmpty()
    {
        var accessHash = new Mock<IAccessHashHelper2>(MockBehavior.Loose);
        var fromMsg = new Mock<IFromMessagePeerResolver>(MockBehavior.Loose);
        fromMsg.Setup(x => x.ResolveChannelIdAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputPeer>(), 42, ChannelIdValue))
            .ReturnsAsync(ChannelIdValue);

        var resolver = new ChannelInputResolver(accessHash.Object, fromMsg.Object);

        var id1 = await resolver.ResolveChannelIdAsync(MakeInput(), new TInputChannel { ChannelId = ChannelIdValue, AccessHash = 99 });
        id1.ShouldBe(ChannelIdValue);
        accessHash.Verify(x => x.CheckAccessHashAsync(It.IsAny<IRequestInput>(), It.IsAny<TInputChannel>()), Times.Once);

        var id2 = await resolver.ResolveChannelIdAsync(MakeInput(), new TInputChannelFromMessage
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelIdValue, AccessHash = 99 },
            MsgId = 42,
            ChannelId = ChannelIdValue
        });
        id2.ShouldBe(ChannelIdValue);

        var ex = await Should.ThrowAsync<RpcException>(() =>
            resolver.ResolveChannelIdAsync(MakeInput(), new TInputChannelEmpty()));
        ex.RpcError.Message.ShouldBe("CHANNEL_INVALID");

        (await resolver.ResolveOptionalChannelIdAsync(MakeInput(), new TInputChannelEmpty())).ShouldBeNull();
    }

    [Fact]
    public async Task SetStickersHandler_ValidatesSupergroup_AndPublishesCommand()
    {
        var resolver = new Mock<IChannelInputResolver>();
        resolver.Setup(x => x.ResolveChannelIdAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputChannel>()))
            .ReturnsAsync(ChannelIdValue);

        var ch = new Mock<IChannelReadModel>(MockBehavior.Loose);
        ch.SetupGet(x => x.ChannelId).Returns(ChannelIdValue);
        ch.SetupGet(x => x.Broadcast).Returns(false);
        ch.SetupGet(x => x.AdminList).Returns([]);

        var channelApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        channelApp.Setup(x => x.GetAsync(It.Is<long?>(id => id == ChannelIdValue))).ReturnsAsync(ch.Object);

        var adminChecker = new Mock<IChannelAdminRightsChecker>(MockBehavior.Loose);
        var stickerStore = new Mock<IStickerSetStore>(MockBehavior.Loose);
        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var eventBus = new Mock<IEventBus>(MockBehavior.Loose);
        var notifier = new Mock<IChannelUpdateNotifier>(MockBehavior.Loose);

        var packDoc = new BsonDocument
        {
            ["StickerSetId"] = 9001L,
            ["AccessHash"] = 9002L,
            ["Title"] = "Valid Pack",
            ["ShortName"] = "valid_pack",
            ["Count"] = 12,
            ["Hash"] = 77
        };
        stickerStore.Setup(x => x.FindAsync(It.IsAny<IInputStickerSet>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StickerSetLookup(packDoc));
        stickerStore.Setup(x => x.GetStickerSetType(packDoc)).Returns(StickerSetType.Regular);

        var handler = new SetStickersHandler(
            resolver.Object,
            channelApp.Object,
            adminChecker.Object,
            stickerStore.Object,
            MockMongo(),
            commandBus.Object,
            eventBus.Object,
            notifier.Object);

        Unwrap<TBoolTrue>(await handler.HandleAsync(MakeInput(), new RequestSetStickers
        {
            Channel = new TInputChannel { ChannelId = ChannelIdValue, AccessHash = 1 },
            Stickerset = new TInputStickerSetShortName { ShortName = "valid_pack" }
        }));
        commandBus.Verify(x => x.PublishAsync(
            It.Is<SetChannelStickerSetCommand>(c => c.StickerSetId == 9001 && c.StickerSetShortName == "valid_pack"),
            It.IsAny<CancellationToken>()), Times.Once);
        notifier.Verify(x => x.NotifyChannelChangedAsync(It.IsAny<IRequestInput>(), ChannelIdValue), Times.Once);

        Unwrap<TBoolTrue>(await handler.HandleAsync(MakeInput(), new RequestSetStickers
        {
            Channel = new TInputChannel { ChannelId = ChannelIdValue, AccessHash = 1 },
            Stickerset = new TInputStickerSetEmpty()
        }));
        commandBus.Verify(x => x.PublishAsync(
            It.Is<SetChannelStickerSetCommand>(c => c.StickerSetId == null),
            It.IsAny<CancellationToken>()), Times.Once);

        ch.SetupGet(x => x.Broadcast).Returns(true);
        var exBroadcast = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(MakeInput(), new RequestSetStickers
        {
            Channel = new TInputChannel { ChannelId = ChannelIdValue, AccessHash = 1 },
            Stickerset = new TInputStickerSetEmpty()
        }));
        exBroadcast.RpcError.Message.ShouldBe("CHANNEL_INVALID");
    }

    [Fact]
    public async Task ToggleViewForumAsMessages_ConvertToGigagroup_ToggleForum_ToggleJoinToSend_PublishEventFlowCommands()
    {
        var resolver = new Mock<IChannelInputResolver>();
        resolver.Setup(x => x.ResolveChannelIdAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputChannel>()))
            .ReturnsAsync(ChannelIdValue);

        var ch = new Mock<IChannelReadModel>(MockBehavior.Loose);
        ch.SetupGet(x => x.ChannelId).Returns(ChannelIdValue);
        ch.SetupGet(x => x.Broadcast).Returns(false);
        ch.SetupGet(x => x.Forum).Returns(false);
        ch.SetupGet(x => x.Gigagroup).Returns(false);
        ch.SetupGet(x => x.ParticipantsCount).Returns(250);

        var channelApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        channelApp.Setup(x => x.GetAsync(It.Is<long?>(id => id == ChannelIdValue))).ReturnsAsync(ch.Object);

        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var eventBus = new Mock<IEventBus>(MockBehavior.Loose);
        var sender = new Mock<IObjectMessageSender>(MockBehavior.Loose);
        var notifier = new Mock<IChannelUpdateNotifier>(MockBehavior.Loose);
        var adminChecker = new Mock<IChannelAdminRightsChecker>(MockBehavior.Loose);
        var chatConverter = new Mock<IChatConverterService>(MockBehavior.Loose);
        chatConverter.Setup(x => x.GetChannelAsync(It.IsAny<IRequestInput>(), ChannelIdValue, It.IsAny<bool>(), It.IsAny<bool?>(), It.IsAny<bool>()))
            .ReturnsAsync(new TChannel { Id = ChannelIdValue, Title = "G" });

        var viewHandler = new ToggleViewForumAsMessagesHandler(resolver.Object, channelApp.Object, commandBus.Object, sender.Object);
        var viewRes = Unwrap<TUpdates>(await viewHandler.HandleAsync(MakeInput(), new RequestToggleViewForumAsMessages
        {
            Channel = new TInputChannel { ChannelId = ChannelIdValue, AccessHash = 1 },
            Enabled = true
        }));
        viewRes.Updates.OfType<TUpdateChannelViewForumAsMessages>().Single().Enabled.ShouldBeTrue();
        commandBus.Verify(x => x.PublishAsync(It.Is<ToggleViewForumAsMessagesCommand>(c => c.Enabled), It.IsAny<CancellationToken>()), Times.Once);
        sender.Verify(x => x.PushMessageToPeerAsync(It.Is<Peer>(p => p.PeerType == PeerType.User && p.PeerId == UserId),
            It.IsAny<TUpdates>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()), Times.Once);

        var gigaHandler = new ConvertToGigagroupHandler(resolver.Object, channelApp.Object, adminChecker.Object, commandBus.Object, eventBus.Object, chatConverter.Object, notifier.Object);
        Unwrap<TUpdates>(await gigaHandler.HandleAsync(MakeInput(), new RequestConvertToGigagroup { Channel = new TInputChannel { ChannelId = ChannelIdValue, AccessHash = 1 } }));
        commandBus.Verify(x => x.PublishAsync(It.IsAny<ConvertToGigagroupCommand>(), It.IsAny<CancellationToken>()), Times.Once);

        var forumHandler = new ToggleForumHandler(resolver.Object, channelApp.Object, adminChecker.Object, commandBus.Object, eventBus.Object, MockMongo(), chatConverter.Object, notifier.Object);
        var forumRes = Unwrap<TUpdates>(await forumHandler.HandleAsync(MakeInput(), new RequestToggleForum
        {
            Channel = new TInputChannel { ChannelId = ChannelIdValue, AccessHash = 1 },
            Enabled = true,
            Tabs = true
        }));
        ((TChannel)forumRes.Chats.Single()).ForumTabs.ShouldBeTrue();
        commandBus.Verify(x => x.PublishAsync(It.Is<ToggleForumCommand>(c => c.Enabled && c.Tabs), It.IsAny<CancellationToken>()), Times.Once);

        var joinHandler = new ToggleJoinToSendHandler(resolver.Object, channelApp.Object, adminChecker.Object, commandBus.Object, eventBus.Object, chatConverter.Object, notifier.Object);
        var joinRes = Unwrap<TUpdates>(await joinHandler.HandleAsync(MakeInput(), new RequestToggleJoinToSend
        {
            Channel = new TInputChannel { ChannelId = ChannelIdValue, AccessHash = 1 },
            Enabled = true
        }));
        ((TChannel)joinRes.Chats.Single()).JoinToSend.ShouldBeTrue();
        commandBus.Verify(x => x.PublishAsync(It.Is<ToggleJoinToSendCommand>(c => c.Enabled), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExportMessageLinkHandler_UsesJoinChatDomain_SupportsThreadAndSingle_AndEmbedHtml()
    {
        var resolver = new Mock<IChannelInputResolver>();
        resolver.Setup(x => x.ResolveChannelIdAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputChannel>()))
            .ReturnsAsync(ChannelIdValue);

        var ch = new Mock<IChannelReadModel>(MockBehavior.Loose);
        ch.SetupGet(x => x.ChannelId).Returns(ChannelIdValue);
        ch.SetupGet(x => x.UserName).Returns("mychan");

        var channelApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        channelApp.Setup(x => x.GetAsync(It.Is<long?>(id => id == ChannelIdValue))).ReturnsAsync(ch.Object);
        channelApp.Setup(x => x.SendRpcErrorIfNoReadAccessAsync(It.IsAny<IRequestInput>(), ch.Object)).ReturnsAsync(false);

        var msg = new Mock<IMessageReadModel>(MockBehavior.Loose);
        msg.SetupGet(x => x.MessageId).Returns(50);
        msg.SetupGet(x => x.TopMsgId).Returns(10);
        msg.SetupGet(x => x.GroupedId).Returns(999L);

        var qp = new Mock<IQueryProcessor>(MockBehavior.Loose);
        qp.Setup(x => x.ProcessAsync(It.IsAny<GetMessageByPeerIdAndMessageIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(msg.Object);

        var opts = Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions { JoinChatDomain = "https://t.testgram.io" });
        var handler = new ExportMessageLinkHandler(resolver.Object, channelApp.Object, qp.Object, opts);

        var link = Unwrap<TExportedMessageLink>(await handler.HandleAsync(MakeInput(), new RequestExportMessageLink
        {
            Channel = new TInputChannel { ChannelId = ChannelIdValue, AccessHash = 1 },
            Id = 50,
            Thread = true,
            Grouped = false
        }));

        link.Link.ShouldBe("https://t.testgram.io/mychan/50?thread=10&single");
        link.Html.ShouldContain("telegram-post=\"mychan/50\"");

        channelApp.Setup(x => x.SendRpcErrorIfNoReadAccessAsync(It.IsAny<IRequestInput>(), ch.Object)).ReturnsAsync(true);
        var blocked = await handler.HandleAsync(MakeInput(), new RequestExportMessageLink
        {
            Channel = new TInputChannel { ChannelId = ChannelIdValue, AccessHash = 1 },
            Id = 50
        });
        blocked.ShouldBeNull();
    }
}
