using System.Text;
using EventFlow;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.Core;
using MyTelegram.Domain;
using MyTelegram.Domain.Aggregates.Channel;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Domain.Sagas.Events;
using MyTelegram.Domain.Shared;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Converters.ConverterServices.Messages;
using MyTelegram.Messenger.Handlers.LatestLayer.Contacts;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.Push;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Contacts;
using MyTelegram.Schema.Messages;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Messages;

public sealed class MiscMessagesMongoFixture : IDisposable
{
    private readonly EmbeddedMongoServer? _server =
        EmbeddedMongoServer.MongoAvailable ? EmbeddedMongoServer.Start() : null;

    public IMongoDatabase CreateDatabase()
    {
        if (_server == null)
        {
            throw new InvalidOperationException("mongod is not available.");
        }

        return _server.Client.GetDatabase($"misc_msg_test_{Guid.NewGuid():N}");
    }

    public void Dispose() => _server?.Dispose();
}

public class MiscMessagesHandlersTests(MiscMessagesMongoFixture mongoFixture) : IClassFixture<MiscMessagesMongoFixture>
{
    private const long SelfId = 2010801;
    private const long PeerUserId = 2010802;
    private const long BotUserId = 600000000801;
    private const long GroupId = 1000000801;
    private const long BroadcastId = 1000000802;

    // ------------------------------------------------------------------
    // 1. GetOnlinesHandler
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetOnlinesHandler_CountsOnlineMembers_AndValidatesPeer()
    {
        var peerHelper = new PeerHelper();
        var accessHashHelper = new Mock<IAccessHashHelper2>();
        var channelAppService = new Mock<IChannelAppService>();
        var queryProcessor = new Mock<IQueryProcessor>();
        var statusCache = new Mock<IUserStatusCacheAppService>();

        var group = new Mock<IChannelReadModel>();
        group.SetupGet(c => c.ChannelId).Returns(GroupId);
        group.SetupGet(c => c.Broadcast).Returns(false);
        group.SetupGet(c => c.IsDeleted).Returns(false);

        var broadcast = new Mock<IChannelReadModel>();
        broadcast.SetupGet(c => c.ChannelId).Returns(BroadcastId);
        broadcast.SetupGet(c => c.Broadcast).Returns(true);
        broadcast.SetupGet(c => c.IsDeleted).Returns(false);

        channelAppService.Setup(c => c.GetAsync((long?)GroupId)).ReturnsAsync(group.Object);
        channelAppService.Setup(c => c.GetAsync((long?)BroadcastId)).ReturnsAsync(broadcast.Object);
        channelAppService.Setup(c => c.SendRpcErrorIfNoReadAccessAsync(It.IsAny<IRequestInput>(), It.IsAny<IChannelReadModel>()))
            .ReturnsAsync(false);

        queryProcessor.Setup(q => q.ProcessAsync(new GetChannelMemberListQuery(GroupId), It.IsAny<CancellationToken>()))
            .ReturnsAsync([SelfId, PeerUserId, 2010803L]);

        statusCache.Setup(s => s.GetUserStatus(SelfId)).Returns(new TUserStatusOnline { Expires = 999999999 });
        statusCache.Setup(s => s.GetUserStatus(PeerUserId)).Returns(new TUserStatusOnline { Expires = 999999999 });
        statusCache.Setup(s => s.GetUserStatus(2010803L)).Returns(new TUserStatusOffline { WasOnline = 100 });

        var handler = new GetOnlinesHandler(
            peerHelper,
            accessHashHelper.Object,
            channelAppService.Object,
            queryProcessor.Object,
            statusCache.Object);

        var res = Unwrap<TChatOnlines>(await handler.HandleAsync(CreateInput(SelfId), new RequestGetOnlines
        {
            Peer = new TInputPeerChannel { ChannelId = GroupId, AccessHash = 1 }
        }));
        res.Onlines.ShouldBe(2);

        // Broadcast channel returns 0
        var broadcastRes = Unwrap<TChatOnlines>(await handler.HandleAsync(CreateInput(SelfId), new RequestGetOnlines
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastId, AccessHash = 1 }
        }));
        broadcastRes.Onlines.ShouldBe(0);

        // User peer -> PEER_ID_INVALID
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestGetOnlines
        {
            Peer = new TInputPeerUser { UserId = PeerUserId, AccessHash = 1 }
        }))).RpcError.Message.ShouldBe("PEER_ID_INVALID");

        // Missing channel -> CHANNEL_INVALID
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestGetOnlines
        {
            Peer = new TInputPeerChannel { ChannelId = 1999999999, AccessHash = 1 }
        }))).RpcError.Message.ShouldBe("CHANNEL_INVALID");
    }

    // ------------------------------------------------------------------
    // 2. SendScreenshotNotificationHandler
    // ------------------------------------------------------------------

    [Fact]
    public async Task SendScreenshotNotificationHandler_ValidatesAndSendsServiceMessage()
    {
        var peerHelper = new PeerHelper();
        var accessHashHelper = new Mock<IAccessHashHelper2>();
        var userAppService = new Mock<IUserAppService>();
        var blockCache = new Mock<IBlockCacheAppService>();
        var queryProcessor = new Mock<IQueryProcessor>();
        var messageAppService = new Mock<IMessageAppService>();

        var activeUser = new Mock<IUserReadModel>();
        activeUser.SetupGet(u => u.UserId).Returns(PeerUserId);
        activeUser.SetupGet(u => u.IsDeleted).Returns(false);

        var deletedUser = new Mock<IUserReadModel>();
        deletedUser.SetupGet(u => u.UserId).Returns(2010899L);
        deletedUser.SetupGet(u => u.IsDeleted).Returns(true);

        userAppService.Setup(u => u.GetAsync((long?)PeerUserId)).ReturnsAsync(activeUser.Object);
        userAppService.Setup(u => u.GetAsync((long?)2010899L)).ReturnsAsync(deletedUser.Object);

        List<SendMessageInput>? captured = null;
        messageAppService.Setup(m => m.SendMessageAsync(It.IsAny<List<SendMessageInput>>()))
            .Callback<List<SendMessageInput>>(l => captured = l)
            .Returns(Task.CompletedTask);

        var handler = new SendScreenshotNotificationHandler(
            peerHelper,
            accessHashHelper.Object,
            userAppService.Object,
            blockCache.Object,
            queryProcessor.Object,
            messageAppService.Object);

        // Self peer rejected
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestSendScreenshotNotification
        {
            Peer = new TInputPeerSelf(),
            ReplyTo = new TInputReplyToMessage { ReplyToMsgId = 0 },
            RandomId = 1
        }))).RpcError.Message.ShouldBe("PEER_ID_INVALID");

        // Channel peer rejected
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestSendScreenshotNotification
        {
            Peer = new TInputPeerChannel { ChannelId = GroupId, AccessHash = 1 },
            ReplyTo = new TInputReplyToMessage { ReplyToMsgId = 0 },
            RandomId = 2
        }))).RpcError.Message.ShouldBe("PEER_ID_INVALID");

        // Deleted user -> INPUT_USER_DEACTIVATED
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestSendScreenshotNotification
        {
            Peer = new TInputPeerUser { UserId = 2010899L, AccessHash = 1 },
            ReplyTo = new TInputReplyToMessage { ReplyToMsgId = 0 },
            RandomId = 3
        }))).RpcError.Message.ShouldBe("INPUT_USER_DEACTIVATED");

        // Valid request with ReplyToMsgId = 0
        var updates = Unwrap<TUpdates>(await handler.HandleAsync(CreateInput(SelfId), new RequestSendScreenshotNotification
        {
            Peer = new TInputPeerUser { UserId = PeerUserId, AccessHash = 1 },
            ReplyTo = new TInputReplyToMessage { ReplyToMsgId = 0 },
            RandomId = 444555L
        }));

        updates.Updates.ShouldNotBeNull();
        updates.Users.ShouldNotBeNull();
        updates.Chats.ShouldNotBeNull();
        updates.Date.ShouldBeGreaterThan(0);

        captured.ShouldNotBeNull();
        captured!.Count.ShouldBe(1);
        captured[0].SendMessageType.ShouldBe(SendMessageType.MessageService);
        captured[0].MessageAction.ShouldBeOfType<TMessageActionScreenshotTaken>();
        captured[0].ToPeer.PeerId.ShouldBe(PeerUserId);
        captured[0].InputReplyTo.ShouldBeNull();
        captured[0].RequestInfo.ReqMsgId.ShouldBe(0);

        // Missing reply_to message -> REPLY_MESSAGE_ID_INVALID
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestSendScreenshotNotification
        {
            Peer = new TInputPeerUser { UserId = PeerUserId, AccessHash = 1 },
            ReplyTo = new TInputReplyToMessage { ReplyToMsgId = 999 },
            RandomId = 444556L
        }))).RpcError.Message.ShouldBe("REPLY_MESSAGE_ID_INVALID");

        // Blocked user -> YOU_BLOCKED_USER
        blockCache.Setup(b => b.IsBlockedAsync(SelfId, PeerUserId)).ReturnsAsync(true);
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestSendScreenshotNotification
        {
            Peer = new TInputPeerUser { UserId = PeerUserId, AccessHash = 1 },
            ReplyTo = new TInputReplyToMessage { ReplyToMsgId = 0 },
            RandomId = 444557L
        }))).RpcError.Message.ShouldBe("YOU_BLOCKED_USER");
    }

    // ------------------------------------------------------------------
    // 3. ReportMusicListenHandler
    // ------------------------------------------------------------------

    [RequiresMongoDbFact]
    public async Task ReportMusicListenHandler_ValidatesAndPersistsMetric()
    {
        typeof(ReportMusicListenHandler).Namespace.ShouldBe("MyTelegram.Messenger.Handlers.LatestLayer.Messages");

        var db = mongoFixture.CreateDatabase();
        var accessHashHelper = new Mock<IAccessHashHelper2>();
        var handler = new ReportMusicListenHandler(accessHashHelper.Object, db);

        // Empty document -> DOCUMENT_INVALID
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestReportMusicListen
        {
            Id = new TInputDocumentEmpty(),
            ListenedDuration = 30
        }))).RpcError.Message.ShouldBe("DOCUMENT_INVALID");

        // Non-positive duration -> SECONDS_INVALID
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestReportMusicListen
        {
            Id = new TInputDocument { Id = 777, AccessHash = 123, FileReference = ReadOnlyMemory<byte>.Empty },
            ListenedDuration = 0
        }))).RpcError.Message.ShouldBe("SECONDS_INVALID");

        var res = Unwrap<IBool>(await handler.HandleAsync(CreateInput(SelfId), new RequestReportMusicListen
        {
            Id = new TInputDocument { Id = 777, AccessHash = 123, FileReference = ReadOnlyMemory<byte>.Empty },
            ListenedDuration = 45
        }));
        res.ShouldBeOfType<TBoolTrue>();

        var doc = await db.GetCollection<BsonDocument>(ReportMusicListenHandler.CollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("document_id", 777L))
            .FirstOrDefaultAsync();
        doc.ShouldNotBeNull();
        doc!["user_id"].AsInt64.ShouldBe(SelfId);
        doc["listened_duration"].AsInt32.ShouldBe(45);
    }

    // ------------------------------------------------------------------
    // 4. ReportHandler (multi-step flow)
    // ------------------------------------------------------------------

    [RequiresMongoDbFact]
    public async Task ReportHandler_ExecutesMultiStepFlow_AndPersistsReport()
    {
        var db = mongoFixture.CreateDatabase();
        var peerHelper = new PeerHelper();
        var accessHashHelper = new Mock<IAccessHashHelper2>();
        var userAppService = new Mock<IUserAppService>();
        var channelAppService = new Mock<IChannelAppService>();
        var queryProcessor = new Mock<IQueryProcessor>();

        var targetUser = new Mock<IUserReadModel>();
        targetUser.SetupGet(u => u.UserId).Returns(PeerUserId);
        userAppService.Setup(u => u.GetAsync((long?)PeerUserId)).ReturnsAsync(targetUser.Object);

        var msg = new Mock<IMessageReadModel>();
        msg.SetupGet(m => m.MessageId).Returns(50);
        msg.SetupGet(m => m.ToPeerId).Returns(PeerUserId);
        msg.SetupGet(m => m.SenderUserId).Returns(PeerUserId);

        queryProcessor.Setup(q => q.ProcessAsync(It.IsAny<GetMessagesByOwnerAndMessageIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([msg.Object]);

        var handler = new ReportHandler(
            peerHelper,
            accessHashHelper.Object,
            userAppService.Object,
            channelAppService.Object,
            queryProcessor.Object,
            db);

        var peer = new TInputPeerUser { UserId = PeerUserId, AccessHash = 1 };

        // Empty message IDs -> MESSAGE_ID_INVALID
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestReport
        {
            Peer = peer,
            Id = [],
            Option = ReadOnlyMemory<byte>.Empty,
            Message = string.Empty
        }))).RpcError.Message.ShouldBe("MESSAGE_ID_INVALID");

        // Step 1: empty option -> top-level menu
        var step1 = Unwrap<IReportResult>(await handler.HandleAsync(CreateInput(SelfId), new RequestReport
        {
            Peer = peer,
            Id = [50],
            Option = ReadOnlyMemory<byte>.Empty,
            Message = string.Empty
        })).ShouldBeOfType<TReportResultChooseOption>();
        step1.Options.Count.ShouldBeGreaterThan(0);

        // Step 2: select "scam" -> sub-options
        var step2 = Unwrap<IReportResult>(await handler.HandleAsync(CreateInput(SelfId), new RequestReport
        {
            Peer = peer,
            Id = [50],
            Option = Encoding.UTF8.GetBytes("scam"),
            Message = string.Empty
        })).ShouldBeOfType<TReportResultChooseOption>();
        step2.Options.Any(o => Encoding.UTF8.GetString(o.Option.Span) == "scam:phishing").ShouldBeTrue();

        // Step 3: select leaf "scam:phishing" -> TReportResultAddComment
        var step3 = Unwrap<IReportResult>(await handler.HandleAsync(CreateInput(SelfId), new RequestReport
        {
            Peer = peer,
            Id = [50],
            Option = Encoding.UTF8.GetBytes("scam:phishing"),
            Message = string.Empty
        })).ShouldBeOfType<TReportResultAddComment>();
        step3.Optional.ShouldBeTrue();

        // Step 4: submit with comment -> persisted + TReportResultReported
        var step4 = Unwrap<IReportResult>(await handler.HandleAsync(CreateInput(SelfId), new RequestReport
        {
            Peer = peer,
            Id = [50],
            Option = step3.Option,
            Message = "Phishing link"
        }));
        step4.ShouldBeOfType<TReportResultReported>();

        var saved = await db.GetCollection<BsonDocument>(ReportHandler.CollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("reporter_user_id", SelfId))
            .FirstOrDefaultAsync();
        saved.ShouldNotBeNull();
        saved!["reason"].AsString.ShouldBe("scam:phishing");
        saved["message"].AsString.ShouldBe("Phishing link");

        // Comment-required option ("other") rejects empty message with MESSAGE_REQUIRED
        var otherStep = Unwrap<IReportResult>(await handler.HandleAsync(CreateInput(SelfId), new RequestReport
        {
            Peer = peer,
            Id = [50],
            Option = Encoding.UTF8.GetBytes("other"),
            Message = string.Empty
        })).ShouldBeOfType<TReportResultAddComment>();
        otherStep.Optional.ShouldBeFalse();

        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestReport
        {
            Peer = peer,
            Id = [50],
            Option = otherStep.Option,
            Message = "   "
        }))).RpcError.Message.ShouldBe("MESSAGE_REQUIRED");

        // Invalid option -> OPTION_INVALID
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestReport
        {
            Peer = peer,
            Id = [50],
            Option = Encoding.UTF8.GetBytes("nonexistent_option"),
            Message = string.Empty
        }))).RpcError.Message.ShouldBe("OPTION_INVALID");
    }

    // ------------------------------------------------------------------
    // 5. ReportReadMetricsHandler
    // ------------------------------------------------------------------

    [RequiresMongoDbFact]
    public async Task ReportReadMetricsHandler_ValidatesAndPersistsBatch()
    {
        typeof(ReportReadMetricsHandler).Namespace.ShouldBe("MyTelegram.Messenger.Handlers.LatestLayer.Messages");

        var db = mongoFixture.CreateDatabase();
        var handler = new ReportReadMetricsHandler(
            new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IChannelAppService>(),
            db);

        // Invalid metric MsgId <= 0 -> MESSAGE_ID_INVALID
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestReportReadMetrics
        {
            Peer = new TInputPeerUser { UserId = PeerUserId, AccessHash = 1 },
            Metrics = [new TInputMessageReadMetric { MsgId = 0, ViewId = 1, TimeInViewMs = 100 }]
        }))).RpcError.Message.ShouldBe("MESSAGE_ID_INVALID");

        var res = Unwrap<IBool>(await handler.HandleAsync(CreateInput(SelfId), new RequestReportReadMetrics
        {
            Peer = new TInputPeerUser { UserId = PeerUserId, AccessHash = 1 },
            Metrics =
            [
                new TInputMessageReadMetric
                {
                    MsgId = 10,
                    ViewId = 1001,
                    TimeInViewMs = 1500,
                    ActiveTimeInViewMs = 1200,
                    HeightToViewportRatioPermille = 400,
                    SeenRangeRatioPermille = 1000
                },
                new TInputMessageReadMetric
                {
                    MsgId = 11,
                    ViewId = 1002,
                    TimeInViewMs = 800,
                    ActiveTimeInViewMs = 700,
                    HeightToViewportRatioPermille = 250,
                    SeenRangeRatioPermille = 900
                }
            ]
        }));

        res.ShouldBeOfType<TBoolTrue>();
        var count = await db.GetCollection<BsonDocument>(ReportReadMetricsHandler.CollectionName)
            .CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("user_id", SelfId));
        count.ShouldBe(2);
    }

    // ------------------------------------------------------------------
    // 6. ReceivedMessagesHandler
    // ------------------------------------------------------------------

    [RequiresMongoDbFact]
    public async Task ReceivedMessagesHandler_CancelsPushReceipts_AndReturnsConfirmedInboxIds()
    {
        var db = mongoFixture.CreateDatabase();
        var col = db.GetCollection<BsonDocument>("eventflow-messagereadmodel");
        await col.InsertManyAsync(
        [
            new BsonDocument { ["_id"] = "m-1", ["OwnerPeerId"] = SelfId, ["Out"] = true, ["MessageId"] = 5 },
            new BsonDocument { ["_id"] = "m-2", ["OwnerPeerId"] = SelfId, ["Out"] = false, ["MessageId"] = 10 },
            new BsonDocument { ["_id"] = "m-3", ["OwnerPeerId"] = SelfId, ["Out"] = false, ["MessageId"] = 12 },
            new BsonDocument { ["_id"] = "m-4", ["OwnerPeerId"] = SelfId, ["Out"] = false, ["MessageId"] = 20 },
            new BsonDocument { ["_id"] = "m-5", ["OwnerPeerId"] = PeerUserId, ["Out"] = false, ["MessageId"] = 11 }
        ]);

        var marked = new List<(long PeerId, int MsgId)>();
        var receiptStore = new Mock<IPushDeliveryReceiptStore>();
        receiptStore.Setup(r => r.MarkDeliveredAsync(It.IsAny<long>(), It.IsAny<int>()))
            .Callback<long, int>((p, m) => marked.Add((p, m)))
            .ReturnsAsync(true);

        var handler = new ReceivedMessagesHandler(db, receiptStore.Object);

        // MaxId <= 0 returns empty
        var empty = Unwrap<TVector<IReceivedNotifyMessage>>(await handler.HandleAsync(CreateInput(SelfId), new RequestReceivedMessages { MaxId = 0 }));
        empty.ShouldBeEmpty();

        // First call with MaxId = 15 confirms inbox messages 10 and 12 (excludes Out=true #5, other owner #11, >15 #20)
        var first = Unwrap<TVector<IReceivedNotifyMessage>>(await handler.HandleAsync(CreateInput(SelfId), new RequestReceivedMessages { MaxId = 15 }));
        first.Select(m => m.Id).ShouldBe([10, 12]);
        marked.ShouldBe([(SelfId, 10), (SelfId, 12)]);

        // Re-invoking with MaxId = 15 returns empty (already confirmed)
        var second = Unwrap<TVector<IReceivedNotifyMessage>>(await handler.HandleAsync(CreateInput(SelfId), new RequestReceivedMessages { MaxId = 15 }));
        second.ShouldBeEmpty();

        // Advancing MaxId = 25 confirms only #20
        var third = Unwrap<TVector<IReceivedNotifyMessage>>(await handler.HandleAsync(CreateInput(SelfId), new RequestReceivedMessages { MaxId = 25 }));
        third.Select(m => m.Id).ShouldBe([20]);
    }

    // ------------------------------------------------------------------
    // 7. GetEmojiURLHandler
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetEmojiURLHandler_ValidatesLangCode_AndUsesConfigurableBaseUrl()
    {
        var defaultHandler = new GetEmojiURLHandler();
        var defaultRes = Unwrap<TEmojiURL>(await defaultHandler.HandleAsync(CreateInput(SelfId), new RequestGetEmojiURL { LangCode = "en" }));
        defaultRes.Url.ShouldBe("https://translations.telegram.org/en/emoji");

        var customHandler = new GetEmojiURLHandler(Microsoft.Extensions.Options.Options.Create(new EmojiUrlOptions
        {
            BaseUrl = "https://l10n.example.org/"
        }));
        var customRes = Unwrap<TEmojiURL>(await customHandler.HandleAsync(CreateInput(SelfId), new RequestGetEmojiURL { LangCode = "pt-BR" }));
        customRes.Url.ShouldBe("https://l10n.example.org/pt-br/emoji");

        // Invalid lang codes rejected
        (await Should.ThrowAsync<RpcException>(() => customHandler.HandleAsync(CreateInput(SelfId), new RequestGetEmojiURL { LangCode = "" })))
            .RpcError.Message.ShouldBe("LANG_CODE_INVALID");
        (await Should.ThrowAsync<RpcException>(() => customHandler.HandleAsync(CreateInput(SelfId), new RequestGetEmojiURL { LangCode = "../etc" })))
            .RpcError.Message.ShouldBe("LANG_CODE_INVALID");
    }

    // ------------------------------------------------------------------
    // 8. GetDialogUnreadMarksHandler
    // ------------------------------------------------------------------

    [RequiresMongoDbFact]
    public async Task GetDialogUnreadMarksHandler_ReturnsUnreadMarkedDialogs_WhenParentPeerIsNull()
    {
        var db = mongoFixture.CreateDatabase();
        await db.GetCollection<BsonDocument>("eventflow-dialogreadmodel").InsertManyAsync(
        [
            new BsonDocument { ["_id"] = "d-1", ["OwnerId"] = SelfId, ["ToPeerType"] = (int)PeerType.User, ["ToPeerId"] = PeerUserId, ["UnreadMark"] = true, ["IsDeleted"] = false },
            new BsonDocument { ["_id"] = "d-2", ["OwnerId"] = SelfId, ["ToPeerType"] = (int)PeerType.Channel, ["ToPeerId"] = GroupId, ["UnreadMark"] = true, ["IsDeleted"] = false },
            new BsonDocument { ["_id"] = "d-3", ["OwnerId"] = SelfId, ["ToPeerType"] = (int)PeerType.User, ["ToPeerId"] = 2010899L, ["UnreadMark"] = false, ["IsDeleted"] = false },
            new BsonDocument { ["_id"] = "d-4", ["OwnerId"] = SelfId, ["ToPeerType"] = (int)PeerType.User, ["ToPeerId"] = 2010898L, ["UnreadMark"] = true, ["IsDeleted"] = true },
            new BsonDocument { ["_id"] = "d-5", ["OwnerId"] = PeerUserId, ["ToPeerType"] = (int)PeerType.User, ["ToPeerId"] = SelfId, ["UnreadMark"] = true, ["IsDeleted"] = false }
        ]);

        var handler = new GetDialogUnreadMarksHandler(new PeerHelper(), Mock.Of<IQueryProcessor>(), db);
        var result = Unwrap<TVector<IDialogPeer>>(await handler.HandleAsync(CreateInput(SelfId), new RequestGetDialogUnreadMarks
        {
            ParentPeer = null
        }));

        result.Count.ShouldBe(2);
        var peers = result.OfType<TDialogPeer>().Select(d => d.Peer).ToList();
        peers.OfType<TPeerUser>().ShouldHaveSingleItem().UserId.ShouldBe(PeerUserId);
        peers.OfType<TPeerChannel>().ShouldHaveSingleItem().ChannelId.ShouldBe(GroupId);
    }

    // ------------------------------------------------------------------
    // 9. GetOutboxReadDateHandler
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetOutboxReadDateHandler_EnforcesValidation_Unread_Old_AndPrivacy()
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var queryProcessor = new Mock<IQueryProcessor>();
        var userAppService = new Mock<IUserAppService>();
        var privacyAppService = new Mock<IPrivacyAppService>();
        var accessHashHelper = new Mock<IAccessHashHelper2>();

        var selfUser = new Mock<IUserReadModel>();
        selfUser.SetupGet(u => u.UserId).Returns(SelfId);
        selfUser.SetupGet(u => u.Premium).Returns(false);

        var peerUser = new Mock<IUserReadModel>();
        peerUser.SetupGet(u => u.UserId).Returns(PeerUserId);

        userAppService.Setup(u => u.GetAsync(SelfId)).ReturnsAsync(selfUser.Object);
        userAppService.Setup(u => u.GetAsync((long?)PeerUserId)).ReturnsAsync(peerUser.Object);

        var recentOutMsg = new Mock<IMessageReadModel>();
        recentOutMsg.SetupGet(m => m.MessageId).Returns(10);
        recentOutMsg.SetupGet(m => m.Out).Returns(true);
        recentOutMsg.SetupGet(m => m.SenderUserId).Returns(SelfId);
        recentOutMsg.SetupGet(m => m.ToPeerType).Returns(PeerType.User);
        recentOutMsg.SetupGet(m => m.ToPeerId).Returns(PeerUserId);
        recentOutMsg.SetupGet(m => m.Date).Returns(now - 60);

        queryProcessor.Setup(q => q.ProcessAsync(new GetMessageByIdQuery(MessageId.Create(SelfId, 10).Value), It.IsAny<CancellationToken>()))
            .ReturnsAsync(recentOutMsg.Object);

        var handler = new GetOutboxReadDateHandler(
            queryProcessor.Object,
            userAppService.Object,
            new PeerHelper(),
            privacyAppService.Object,
            accessHashHelper.Object);

        var peer = new TInputPeerUser { UserId = PeerUserId, AccessHash = 1 };

        // Unread message (read date = 0) -> MESSAGE_NOT_READ_YET
        queryProcessor.Setup(q => q.ProcessAsync(It.IsAny<GetOutboxReadDateQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestGetOutboxReadDate
        {
            Peer = peer,
            MsgId = 10
        }))).RpcError.Message.ShouldBe("MESSAGE_NOT_READ_YET");

        // Message older than 7 days -> MESSAGE_TOO_OLD
        var oldMsg = new Mock<IMessageReadModel>();
        oldMsg.SetupGet(m => m.MessageId).Returns(11);
        oldMsg.SetupGet(m => m.Out).Returns(true);
        oldMsg.SetupGet(m => m.SenderUserId).Returns(SelfId);
        oldMsg.SetupGet(m => m.ToPeerType).Returns(PeerType.User);
        oldMsg.SetupGet(m => m.ToPeerId).Returns(PeerUserId);
        oldMsg.SetupGet(m => m.Date).Returns(now - MyTelegramConsts.ChatReadMarkExpirePeriod - 10);
        queryProcessor.Setup(q => q.ProcessAsync(new GetMessageByIdQuery(MessageId.Create(SelfId, 11).Value), It.IsAny<CancellationToken>()))
            .ReturnsAsync(oldMsg.Object);

        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestGetOutboxReadDate
        {
            Peer = peer,
            MsgId = 11
        }))).RpcError.Message.ShouldBe("MESSAGE_TOO_OLD");

        // Recipient HideReadMarks = true -> USER_PRIVACY_RESTRICTED even for Premium caller
        selfUser.SetupGet(u => u.Premium).Returns(true);
        queryProcessor.Setup(q => q.ProcessAsync(It.IsAny<GetOutboxReadDateQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(now - 10);
        privacyAppService.Setup(p => p.GetGlobalPrivacySettingsAsync(PeerUserId))
            .ReturnsAsync(new GlobalPrivacySettingsCacheItem(false, false, false, HideReadMarks: true, false, null));

        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestGetOutboxReadDate
        {
            Peer = peer,
            MsgId = 10
        }))).RpcError.Message.ShouldBe("USER_PRIVACY_RESTRICTED");

        // When recipient allows, non-Premium caller with own HideReadMarks = true -> YOUR_PRIVACY_RESTRICTED
        selfUser.SetupGet(u => u.Premium).Returns(false);
        privacyAppService.Setup(p => p.GetGlobalPrivacySettingsAsync(PeerUserId))
            .ReturnsAsync(new GlobalPrivacySettingsCacheItem(false, false, false, HideReadMarks: false, false, null));
        privacyAppService.Setup(p => p.GetGlobalPrivacySettingsAsync(SelfId))
            .ReturnsAsync(new GlobalPrivacySettingsCacheItem(false, false, false, HideReadMarks: true, false, null));

        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestGetOutboxReadDate
        {
            Peer = peer,
            MsgId = 10
        }))).RpcError.Message.ShouldBe("YOUR_PRIVACY_RESTRICTED");

        // Premium caller with own HideReadMarks = true succeeds when recipient allows
        selfUser.SetupGet(u => u.Premium).Returns(true);
        var ok = Unwrap<TOutboxReadDate>(await handler.HandleAsync(CreateInput(SelfId), new RequestGetOutboxReadDate
        {
            Peer = peer,
            MsgId = 10
        }));
        ok.Date.ShouldBe(now - 10);
    }

    // ------------------------------------------------------------------
    // 10. GetMessageReadParticipantsHandler
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetMessageReadParticipantsHandler_EnforcesChatTooBig_AndMsgTooOld()
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var queryProcessor = new Mock<IQueryProcessor>();
        var channelAppService = new Mock<IChannelAppService>();
        var accessHashHelper = new Mock<IAccessHashHelper2>();

        var bigGroup = new Mock<IChannelReadModel>();
        bigGroup.SetupGet(c => c.ChannelId).Returns(GroupId);
        bigGroup.SetupGet(c => c.Broadcast).Returns(false);
        bigGroup.SetupGet(c => c.IsDeleted).Returns(false);
        bigGroup.SetupGet(c => c.ParticipantsCount).Returns(150);

        var smallGroup = new Mock<IChannelReadModel>();
        smallGroup.SetupGet(c => c.ChannelId).Returns(1000000803L);
        smallGroup.SetupGet(c => c.Broadcast).Returns(false);
        smallGroup.SetupGet(c => c.IsDeleted).Returns(false);
        smallGroup.SetupGet(c => c.ParticipantsCount).Returns(25);

        channelAppService.Setup(c => c.GetAsync((long?)GroupId)).ReturnsAsync(bigGroup.Object);
        channelAppService.Setup(c => c.GetAsync((long?)1000000803L)).ReturnsAsync(smallGroup.Object);
        channelAppService.Setup(c => c.SendRpcErrorIfNotChannelMemberAsync(It.IsAny<IRequestInput>(), It.IsAny<IChannelReadModel>()))
            .ReturnsAsync(false);

        var handler = new GetMessageReadParticipantsHandler(
            queryProcessor.Object,
            new PeerHelper(),
            channelAppService.Object,
            accessHashHelper.Object);

        // Group > 100 members -> CHAT_TOO_BIG
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestGetMessageReadParticipants
        {
            Peer = new TInputPeerChannel { ChannelId = GroupId, AccessHash = 1 },
            MsgId = 1
        }))).RpcError.Message.ShouldBe("CHAT_TOO_BIG");

        // Old message (> 7 days) -> MSG_TOO_OLD
        var oldMsg = new Mock<IMessageReadModel>();
        oldMsg.SetupGet(m => m.MessageId).Returns(1);
        oldMsg.SetupGet(m => m.Date).Returns(now - MyTelegramConsts.ChatReadMarkExpirePeriod - 60);
        queryProcessor.Setup(q => q.ProcessAsync(new GetMessageByPeerIdAndMessageIdQuery(1000000803L, 1), It.IsAny<CancellationToken>()))
            .ReturnsAsync(oldMsg.Object);

        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), new RequestGetMessageReadParticipants
        {
            Peer = new TInputPeerChannel { ChannelId = 1000000803L, AccessHash = 1 },
            MsgId = 1
        }))).RpcError.Message.ShouldBe("MSG_TOO_OLD");

        // Valid recent message returns read participants
        var freshMsg = new Mock<IMessageReadModel>();
        freshMsg.SetupGet(m => m.MessageId).Returns(2);
        freshMsg.SetupGet(m => m.Date).Returns(now - 30);
        queryProcessor.Setup(q => q.ProcessAsync(new GetMessageByPeerIdAndMessageIdQuery(1000000803L, 2), It.IsAny<CancellationToken>()))
            .ReturnsAsync(freshMsg.Object);

        var reader = new Mock<IReadingHistoryReadModel>();
        reader.SetupGet(r => r.ReaderPeerId).Returns(PeerUserId);
        reader.SetupGet(r => r.Date).Returns(now - 5);
        queryProcessor.Setup(q => q.ProcessAsync(It.IsAny<GetMessageReadParticipantsQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([reader.Object]);

        var result = Unwrap<TVector<IReadParticipantDate>>(await handler.HandleAsync(CreateInput(SelfId), new RequestGetMessageReadParticipants
        {
            Peer = new TInputPeerChannel { ChannelId = 1000000803L, AccessHash = 1 },
            MsgId = 2
        }));

        result.Count.ShouldBe(1);
        result[0].UserId.ShouldBe(PeerUserId);
        result[0].Date.ShouldBe(now - 5);
    }

    // ------------------------------------------------------------------
    // 11. GetMessagesHandler (ID, ReplyTo, Pinned, CallbackQuery)
    // ------------------------------------------------------------------

    [RequiresMongoDbFact]
    public async Task GetMessagesHandler_Supports_Id_ReplyTo_Pinned_And_CallbackQuery()
    {
        var db = mongoFixture.CreateDatabase();

        // Seed pinned message in Saved Messages
        await db.GetCollection<BsonDocument>("eventflow-messagereadmodel").InsertOneAsync(new BsonDocument
        {
            ["_id"] = "pin-1",
            ["OwnerPeerId"] = BotUserId,
            ["ToPeerId"] = BotUserId,
            ["MessageId"] = 300,
            ["Pinned"] = true
        });

        // Seed pending callback query owned by BotUserId for a message in PeerUserId's mailbox
        await db.GetCollection<BsonDocument>("pending_callback_queries").InsertOneAsync(new BsonDocument
        {
            ["_id"] = "pending_callback_queries-777",
            ["query_id"] = 777L,
            ["bot_id"] = BotUserId,
            ["user_id"] = PeerUserId,
            ["peer_id"] = BotUserId,
            ["msg_id"] = 400
        });

        var replySource = new Mock<IMessageReadModel>();
        replySource.SetupGet(m => m.MessageId).Returns(200);
        replySource.SetupGet(m => m.ReplyToMsgId).Returns(199);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(q => q.ProcessAsync(It.IsAny<GetMessagesByOwnerAndMessageIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([replySource.Object]);

        var fetchedInputs = new List<GetMessagesInput>();
        var msgService = new Mock<IMessageAppService>();
        msgService.Setup(m => m.GetMessagesAsync(It.IsAny<GetMessagesInput>()))
            .Callback<GetMessagesInput>(i => fetchedInputs.Add(i))
            .ReturnsAsync(new GetMessageOutput());

        var converter = new Mock<IGetHistoryConverterService>();
        converter.Setup(c => c.ToMessages(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<GetMessageOutput>()))
            .Returns(new TMessages { Chats = [], Messages = [], Users = [], Topics = [] });

        var handler = new MyTelegram.Messenger.Handlers.LatestLayer.Messages.GetMessagesHandler(
            msgService.Object,
            converter.Object,
            queryProcessor.Object,
            db);

        await handler.HandleAsync(CreateInput(BotUserId), new RequestGetMessages
        {
            Id =
            [
                new TInputMessageID { Id = 100 },
                new TInputMessageReplyTo { Id = 200 },
                new TInputMessagePinned(),
                new TInputMessageCallbackQuery { Id = 400, QueryId = 777L },
                new TInputMessageCallbackQuery { Id = 999, QueryId = 888L } // unknown queryId ignored
            ]
        });

        var selfFetch = fetchedInputs.Single(f => f.OwnerPeerId == BotUserId);
        selfFetch.MessageIdList.ShouldBe([100, 199, 300]);

        var callbackFetch = fetchedInputs.Single(f => f.OwnerPeerId == PeerUserId);
        callbackFetch.MessageIdList.ShouldBe([400]);
    }

    // ------------------------------------------------------------------
    // 12. HideAllChatJoinRequestsHandler (empty/null link allowed)
    // ------------------------------------------------------------------

    [RequiresMongoDbFact]
    public async Task HideAllChatJoinRequestsHandler_AllowsEmptyLink_AndFiltersWhenLinkProvided()
    {
        var db = mongoFixture.CreateDatabase();
        var queryProcessor = new Mock<IQueryProcessor>();
        var channelAppService = new Mock<IChannelAppService>();
        var chatConverter = new Mock<IChatConverterService>();
        var adminChecker = new Mock<IChannelAdminRightsChecker>();
        var commandBus = new Mock<ICommandBus>();
        var premiumLimitGuard = new Mock<IPremiumLimitGuard>();

        var channel = new Mock<IChannelReadModel>();
        channel.SetupGet(c => c.ChannelId).Returns(GroupId);
        channel.SetupGet(c => c.IsDeleted).Returns(false);
        channel.SetupGet(c => c.TopMessageId).Returns(10);
        channelAppService.Setup(c => c.GetAsync((long?)GroupId)).ReturnsAsync(channel.Object);

        chatConverter.Setup(c => c.GetChannelAsync(It.IsAny<IRequestWithAccessHashKeyId>(), GroupId, false, false, It.IsAny<bool>()))
            .ReturnsAsync(new TChannel { Id = GroupId, Title = "Group", Photo = new TChatPhotoEmpty(), Date = 1 });

        var req1 = new Mock<IJoinChannelRequestReadModel>();
        req1.SetupGet(r => r.UserId).Returns(PeerUserId);
        req1.SetupGet(r => r.IsJoinRequestProcessed).Returns(false);
        req1.SetupGet(r => r.InviteId).Returns(55L);

        GetChatInviteImportersQuery? capturedQuery = null;
        queryProcessor.Setup(q => q.ProcessAsync(It.IsAny<GetChatInviteImportersQuery>(), It.IsAny<CancellationToken>()))
            .Callback<IQuery<IReadOnlyCollection<IJoinChannelRequestReadModel>>, CancellationToken>((q, _) =>
                capturedQuery = (GetChatInviteImportersQuery)q)
            .ReturnsAsync([req1.Object]);

        var publishedCommands = new List<HideChatJoinRequestCommand>();
        commandBus.Setup(c => c.PublishAsync(It.IsAny<HideChatJoinRequestCommand>(), It.IsAny<CancellationToken>()))
            .Callback((global::EventFlow.Commands.ICommand<JoinChannelAggregate, JoinChannelId, global::EventFlow.Aggregates.ExecutionResults.IExecutionResult> cmd, CancellationToken _) =>
                publishedCommands.Add((HideChatJoinRequestCommand)cmd))
            .ReturnsAsync(global::EventFlow.Aggregates.ExecutionResults.ExecutionResult.Success());

        var handler = new HideAllChatJoinRequestsHandler(
            queryProcessor.Object,
            new PeerHelper(),
            channelAppService.Object,
            chatConverter.Object,
            adminChecker.Object,
            commandBus.Object,
            new ChatInviteLinkHelper(),
            Mock.Of<IChatInviteExportedConverterService>(),
            db,
            premiumLimitGuard.Object);

        // Empty/null Link succeeds and passes InviteId = null
        var res = Unwrap<IUpdates>(await handler.HandleAsync(CreateInput(SelfId), new RequestHideAllChatJoinRequests
        {
            Peer = new TInputPeerChannel { ChannelId = GroupId, AccessHash = 1 },
            Approved = false,
            Link = null
        }));

        res.ShouldBeOfType<TUpdates>();
        capturedQuery.ShouldNotBeNull();
        capturedQuery!.InviteId.ShouldBeNull();
        publishedCommands.ShouldHaveSingleItem().UserId.ShouldBe(PeerUserId);
        publishedCommands[0].Approved.ShouldBeFalse();

        // Specific Link filters by InviteId
        var invite = new Mock<IChatInviteReadModel>();
        invite.SetupGet(i => i.PeerId).Returns(GroupId);
        invite.SetupGet(i => i.InviteId).Returns(55L);
        queryProcessor.Setup(q => q.ProcessAsync(new GetChatInviteByLinkQuery("abc123"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(invite.Object);

        await handler.HandleAsync(CreateInput(SelfId), new RequestHideAllChatJoinRequests
        {
            Peer = new TInputPeerChannel { ChannelId = GroupId, AccessHash = 1 },
            Approved = false,
            Link = "https://t.me/+abc123"
        });
        capturedQuery!.InviteId.ShouldBe(55L);
    }

    // ------------------------------------------------------------------
    // 13. SendMessageConverterService
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Channel_text_correlates_only_sender_updates(bool reply)
    {
        var channel = new Peer(PeerType.Channel, GroupId);
        var item = new MessageItem(channel, channel, new Peer(PeerType.User, SelfId), SelfId,
            43, "hello", 1700000000, -1234567890123L, true, Pts: 101,
            InputReplyTo: reply ? new TInputReplyToMessage { ReplyToMsgId = 42 } : null);
        var request = RequestInfo.Empty with { UserId = SelfId, ReqMsgId = 123 };
        var sent = new SendOutboxMessageCompletedSagaEvent(request, [item], null, false, false, []);
        var messages = new Mock<IMessageConverterService>();
        messages.Setup(m => m.ToMessage(It.IsAny<long>(), item, null, false))
            .Returns((long viewer, MessageItem message, List<long>? _, bool _) => new TMessage
            {
                Id = message.MessageId, Message = message.Message, Date = message.Date, Out = viewer == SelfId,
                PeerId = new TPeerChannel { ChannelId = GroupId }
            });
        var sender = new SendMessageConverterService(messages.Object, Mock.Of<IObjectMapper>(),
            NullLogger<SendMessageConverterService>.Instance);
        foreach (var response in new[] { sender.ToUpdates(sent), sender.ToSelfOtherDeviceUpdates(sent) })
        {
            var updates = Assert.IsType<TUpdates>(response).Updates;
            var mapping = Assert.IsType<TUpdateMessageID>(updates.First());
            Assert.Equal(item.RandomId, mapping.RandomId);
            var body = Assert.Single(updates.OfType<TUpdateNewChannelMessage>());
            Assert.Equal(item.MessageId, mapping.Id);
            Assert.Equal(mapping.Id, body.Message.Id);
            Assert.True(Assert.IsType<TMessage>(body.Message).Out);
        }

        var members = new UpdatesConverterService(messages.Object, null!, null!, null!);
        var broadcast = Assert.IsType<TUpdates>(members.ToChannelMessageUpdates(-1, sent));
        var incoming = Assert.IsType<TUpdateNewChannelMessage>(Assert.Single(broadcast.Updates));
        Assert.False(Assert.IsType<TMessage>(incoming.Message).Out);
        Assert.Null(ChannelSendConfirmation.ForMessage(request with { ReqMsgId = 0 }, item));
        Assert.Null(ChannelSendConfirmation.ForMessage(request, item with { FromScheduled = true }));
        Assert.Null(ChannelSendConfirmation.ForMessage(request, item with { SendMessageType = SendMessageType.MessageService }));
    }

    [Fact]
    public void SendMessageConverterService_FixesMentionedFlag_AndHandlesAllPeerTypesWithoutThrowing()
    {
        var msgConverter = new Mock<IMessageConverterService>();
        msgConverter.Setup(m => m.ToMessage(It.IsAny<long>(), It.IsAny<MessageItem>(), It.IsAny<List<long>?>(), It.IsAny<bool>()))
            .Returns((long _, MessageItem item, List<long>? _, bool _) => new TMessage
            {
                Id = item.MessageId,
                Message = item.Message,
                Date = item.Date,
                PeerId = new TPeerUser { UserId = item.ToPeer.PeerId }
            });

        var sut = new SendMessageConverterService(
            msgConverter.Object,
            Mock.Of<IObjectMapper>(),
            NullLogger<SendMessageConverterService>.Instance);

        var unmentionedItem = new MessageItem(
            OwnerPeer: new Peer(PeerType.User, PeerUserId),
            ToPeer: new Peer(PeerType.User, SelfId),
            SenderPeer: new Peer(PeerType.User, SelfId),
            SenderUserId: SelfId,
            MessageId: 10,
            Message: "hello",
            Date: 1_700_000_000,
            RandomId: 1,
            IsOut: false,
            Pts: 3,
            MentionedUserIds: null);

        var shortUnmentioned = sut.ToUpdates(new ReceiveInboxMessageCompletedSagaEvent([unmentionedItem], false, false))
            .ShouldBeOfType<TUpdateShortMessage>();
        shortUnmentioned.Mentioned.ShouldBeFalse();

        var mentionedItem = unmentionedItem with { MentionedUserIds = [PeerUserId] };
        var shortMentioned = sut.ToUpdates(new ReceiveInboxMessageCompletedSagaEvent([mentionedItem], false, false))
            .ShouldBeOfType<TUpdateShortMessage>();
        shortMentioned.Mentioned.ShouldBeTrue();

        // Channel inbox fallback does not throw NotImplementedException
        var channelInbox = unmentionedItem with { ToPeer = new Peer(PeerType.Channel, GroupId) };
        var channelUpdates = sut.ToUpdates(new ReceiveInboxMessageCompletedSagaEvent([channelInbox], false, false))
            .ShouldBeOfType<TUpdates>();
        channelUpdates.Updates.OfType<TUpdateNewChannelMessage>().ShouldHaveSingleItem();

        // Unexpected PeerType in inbox and ToSelfOtherDeviceUpdates does not throw NotImplementedException
        var emptyPeerInbox = unmentionedItem with { ToPeer = new Peer(PeerType.Empty, 0) };
        sut.ToUpdates(new ReceiveInboxMessageCompletedSagaEvent([emptyPeerInbox], false, false))
            .ShouldBeOfType<TUpdates>();

        var emptyPeerOutbox = new SendOutboxMessageCompletedSagaEvent(
            RequestInfo.Empty with { UserId = SelfId },
            [emptyPeerInbox with { IsOut = true }],
            null,
            false,
            false,
            []);
        sut.ToSelfOtherDeviceUpdates(emptyPeerOutbox).ShouldBeOfType<TUpdates>();
    }

    // ------------------------------------------------------------------
    // 14. ExportContactTokenHandler
    // ------------------------------------------------------------------

    [RequiresMongoDbFact]
    public async Task ExportContactTokenHandler_UsesConfiguredJoinChatDomain()
    {
        var db = mongoFixture.CreateDatabase();
        var customHandler = new ExportContactTokenHandler(
            db,
            Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions { JoinChatDomain = "https://chat.testgram.local/" }));

        var res = Unwrap<TExportedContactToken>(await customHandler.HandleAsync(CreateInput(SelfId), new RequestExportContactToken()));
        res.Url.ShouldStartWith("https://chat.testgram.local/contact/");
        res.Expires.ShouldBeGreaterThan(0);

        var bareHostHandler = new ExportContactTokenHandler(
            db,
            Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions { JoinChatDomain = "my.domain.org" }));
        var bareRes = Unwrap<TExportedContactToken>(await bareHostHandler.HandleAsync(CreateInput(SelfId), new RequestExportContactToken()));
        bareRes.Url.ShouldStartWith("https://my.domain.org/contact/");

        var fallbackHandler = new ExportContactTokenHandler(
            db,
            Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions { JoinChatDomain = "" }));
        var fallbackRes = Unwrap<TExportedContactToken>(await fallbackHandler.HandleAsync(CreateInput(SelfId), new RequestExportContactToken()));
        fallbackRes.Url.ShouldStartWith("https://t.me/contact/");
    }

    private static T Unwrap<T>(IObject response) where T : class =>
        response is TRpcResult rpc ? (T)rpc.Result : (T)response;

    [RequiresMongoDbFact]
    public async Task EditChatParticipantRank_AcceptsBothSelfFormsAndEnforcesPermissions()
    {
        var rights = ChatBannedRights.CreateDefaultBannedRights();
        rights.EditRank = false;
        var group = Mock.Of<IChannelReadModel>(channel => channel.DefaultBannedRights == rights);
        var channels = new Mock<IChannelAppService>();
        channels.Setup(service => service.GetAsync(GroupId)).ReturnsAsync(group);
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(processor => processor.ProcessAsync(It.IsAny<GetChannelMemberByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IChannelMemberReadModel>());
        var commands = new Mock<ICommandBus>();
        var handler = new EditChatParticipantRankHandler(commands.Object, new PeerHelper(), channels.Object,
            queries.Object, Mock.Of<IChannelAdminRightsChecker>(), mongoFixture.CreateDatabase());
        var request = new RequestEditChatParticipantRank
        {
            Peer = new TInputPeerChannel { ChannelId = GroupId, AccessHash = 1 },
            Participant = new TInputPeerUser { UserId = SelfId, AccessHash = 1 },
            Rank = "Участник"
        };

        await handler.HandleAsync(CreateInput(SelfId), request);
        request.Participant = new TInputPeerSelf();
        await handler.HandleAsync(CreateInput(SelfId), request);

        request.Participant = new TInputPeerUser { UserId = PeerUserId, AccessHash = 1 };
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), request)))
            .RpcError.Message.ShouldBe("RIGHT_FORBIDDEN");
        rights.EditRank = true;
        request.Participant = new TInputPeerSelf();
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(SelfId), request)))
            .RpcError.Message.ShouldBe("RIGHT_FORBIDDEN");
        commands.Verify(bus => bus.PublishAsync(
            It.Is<EditMemberRankCommand>(command => command.UserId == SelfId && command.Rank == request.Rank),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    private static IRequestInput CreateInput(long userId) => new RequestInput(
        "conn-1",
        ConnectionType.Generic,
        Guid.NewGuid(),
        0,
        1001,
        2001,
        userId,
        3001,
        4001,
        222,
        DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        DeviceType.Unknown,
        "127.0.0.1",
        0,
        0);
}
