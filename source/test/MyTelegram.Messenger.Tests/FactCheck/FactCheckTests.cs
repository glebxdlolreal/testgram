using System.Buffers;
using System.Reflection;
using EventFlow;
using EventFlow.Aggregates.ExecutionResults;
using EventFlow.Commands;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.Converters.Mappers.LatestLayer;
using MyTelegram.Converters.Responses;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Domain.Aggregates.Pts;
using MyTelegram.Domain.Aggregates.Updates;
using MyTelegram.Domain.Shared;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Converters.ConverterServices.Messages;
using MyTelegram.Messenger.Extensions;
using MyTelegram.Messenger.Handlers.LatestLayer.Help;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.QueryServer.EventHandlers;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Emoji;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.Phone;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.StarsSubscriptions;
using MyTelegram.Messenger.Services.Transcription;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Extensions;
using MyTelegram.Schema.Help;
using MyTelegram.Schema.Messages;
using MyTelegram.Services.Extensions;
using MyTelegram.Services.Services;
using MyTelegram.Services.TLObjectConverters;
using Shouldly;

namespace MyTelegram.Messenger.Tests.FactCheck;

/// <summary>
/// Unit and MongoDB integration tests for the Telegram Fact-checks surface:
/// <c>help.getAppConfig</c> (<c>can_edit_factcheck</c>, <c>factcheck_length_limit</c>, hash invalidation),
/// <c>messages.editFactCheck</c>, <c>messages.deleteFactCheck</c>, <c>messages.getFactCheck</c>
/// (strict 1:1 positional contract, empty sentinels, forwarded posts, privacy checks),
/// durable channel &amp; discussion-group PTS/update publishing, <c>MessageConverterService</c>
/// enrichment across batch/single/<c>MessageItem</c> paths, deletion cleanup, and CommandServer routing.
/// See https://corefork.telegram.org/api/factcheck
/// </summary>
public class FactCheckTests
{
    private const long CheckerId = 2_060_100;
    private const long NormalUserId = 2_060_200;
    private const long BotId = MyTelegramConsts.BotUserInitId + 91;
    private const long BroadcastChannelId = 800_000_600_001;
    private const long PrivateBroadcastId = 800_000_600_002;
    private const long SupergroupId = 800_000_600_003;
    private const long DiscussionGroupId = 800_000_600_004;

    private static RequestInput Input(long userId = CheckerId, long permAuthKeyId = 999_001) => new(
        ConnectionId: "conn",
        ConnectionType: ConnectionType.Generic,
        RequestId: Guid.NewGuid(),
        ObjectId: 0,
        ReqMsgId: 2001,
        SeqNumber: 1,
        UserId: userId,
        AuthKeyId: permAuthKeyId + 1,
        PermAuthKeyId: permAuthKeyId,
        Layer: 222,
        Date: (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        DeviceType: DeviceType.Desktop,
        ClientIp: "127.0.0.1",
        SessionId: 1,
        AccessHashKeyId: 1);

    private static IChannelReadModel MockChannel(
        long channelId,
        bool broadcast = true,
        string? userName = "factcheck_news",
        long creatorId = NormalUserId,
        bool isDeleted = false,
        bool isMonoforum = false,
        long? linkedChatId = null)
    {
        var mock = new Mock<IChannelReadModel>(MockBehavior.Loose);
        mock.SetupGet(c => c.ChannelId).Returns(channelId);
        mock.SetupGet(c => c.Broadcast).Returns(broadcast);
        mock.SetupGet(c => c.MegaGroup).Returns(!broadcast);
        mock.SetupGet(c => c.UserName).Returns(userName);
        mock.SetupGet(c => c.CreatorId).Returns(creatorId);
        mock.SetupGet(c => c.IsDeleted).Returns(isDeleted);
        mock.SetupGet(c => c.IsMonoforum).Returns(isMonoforum);
        mock.SetupGet(c => c.LinkedChatId).Returns(linkedChatId);
        mock.SetupGet(c => c.AdminList).Returns([]);
        return mock.Object;
    }

    private static IMessageReadModel MockMessage(
        long ownerPeerId,
        int messageId,
        PeerType toPeerType = PeerType.Channel,
        long? toPeerId = null,
        SendMessageType sendMessageType = SendMessageType.Text,
        IMessageMedia? media = null,
        MessageFwdHeader? fwdHeader = null,
        int? editDate = null,
        bool post = true,
        int pts = 10,
        bool fromScheduled = false,
        bool isQuickReply = false,
        ISuggestedPost? suggestedPost = null)
    {
        var mock = new Mock<IMessageReadModel>(MockBehavior.Loose);
        mock.SetupGet(m => m.OwnerPeerId).Returns(ownerPeerId);
        mock.SetupGet(m => m.MessageId).Returns(messageId);
        mock.SetupGet(m => m.ToPeerType).Returns(toPeerType);
        mock.SetupGet(m => m.ToPeerId).Returns(toPeerId ?? ownerPeerId);
        mock.SetupGet(m => m.SenderPeerId).Returns(NormalUserId);
        mock.SetupGet(m => m.SenderUserId).Returns(NormalUserId);
        mock.SetupGet(m => m.SendMessageType).Returns(sendMessageType);
        mock.SetupGet(m => m.Message).Returns("Original post text");
        mock.SetupGet(m => m.Date).Returns(1_700_000_000);
        mock.SetupGet(m => m.EditDate).Returns(editDate);
        mock.SetupGet(m => m.Post).Returns(post);
        mock.SetupGet(m => m.Pts).Returns(pts);
        mock.SetupGet(m => m.Media2).Returns(media);
        mock.SetupGet(m => m.FwdHeader).Returns(fwdHeader);
        mock.SetupGet(m => m.FromScheduled).Returns(fromScheduled);
        mock.SetupGet(m => m.IsQuickReplyMessage).Returns(isQuickReply);
        mock.SetupGet(m => m.SuggestedPost).Returns(suggestedPost);
        return mock.Object;
    }

    private static MessageConverterService CreateMessageConverter(IMongoDatabase db)
    {
        var mapper = new MessageMapper();
        var msgConverter = new Mock<IMessageConverter>();
        msgConverter.Setup(x => x.ToMessage(It.IsAny<IMessageReadModel>()))
            .Returns<IMessageReadModel>(rm => mapper.Map(rm));
        msgConverter.Setup(x => x.ToMessage(It.IsAny<MessageItem>()))
            .Returns<MessageItem>(item => mapper.Map(item));

        var msgLayered = new Mock<ILayeredService<IMessageConverter>>();
        msgLayered.Setup(x => x.GetConverter(It.IsAny<int>())).Returns(msgConverter.Object);

        var mediaSvc = new Mock<IMessageMediaResponseService>();
        mediaSvc.Setup(x => x.ToLayeredData(It.IsAny<IMessageMedia?>(), It.IsAny<int>()))
            .Returns<IMessageMedia?, int>((m, _) => m);

        var fwdConverter = new Mock<IMessageFwdHeaderConverter>();
        fwdConverter.Setup(x => x.ToMessageFwdHeader(It.IsAny<MessageFwdHeader>()))
            .Returns<MessageFwdHeader>(h => new TMessageFwdHeader
            {
                FromId = h.FromId?.ToPeer(),
                ChannelPost = h.ChannelPost,
                Date = h.Date,
            });
        var fwdLayered = new Mock<ILayeredService<IMessageFwdHeaderConverter>>();
        fwdLayered.Setup(x => x.GetConverter(It.IsAny<int>())).Returns(fwdConverter.Object);

        var options = Mock.Of<IOptionsMonitor<MyTelegramMessengerServerOptions>>(
            o => o.CurrentValue == new MyTelegramMessengerServerOptions());

        return new MessageConverterService(
            mediaSvc.Object,
            msgLayered.Object,
            Mock.Of<ILayeredService<IMessageServiceConverter>>(),
            fwdLayered.Object,
            Mock.Of<ILayeredService<IPollConverter>>(),
            Mock.Of<IDataEncryptionHelper>(),
            options,
            db,
            NullLogger<MessageConverterService>.Instance);
    }

    private static async Task<IObject> InvokeCoreAsync(object handler, IRequestInput input, IObject request)
    {
        var method = handler.GetType().GetMethod("HandleCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(handler, [input, request])!;
        await task;
        return (IObject)task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static Mock<IPeerHelper> CreatePeerHelper()
    {
        var peerHelper = new Mock<IPeerHelper>(MockBehavior.Loose);
        peerHelper.Setup(p => p.IsBotUser(It.IsAny<long>()))
            .Returns<long>(uid => uid is >= MyTelegramConsts.BotUserInitId and <= MyTelegramConsts.ChatIdInitId);
        peerHelper.Setup(p => p.GetPeer(It.IsAny<IInputPeer>(), It.IsAny<long>()))
            .Returns<IInputPeer, long>((ip, selfId) => ip switch
            {
                TInputPeerChannel ch => new Peer(PeerType.Channel, ch.ChannelId),
                TInputPeerChat chat => new Peer(PeerType.Chat, chat.ChatId),
                TInputPeerUser u => new Peer(PeerType.User, u.UserId),
                TInputPeerSelf => new Peer(PeerType.Self, selfId),
                _ => new Peer(PeerType.Empty, 0),
            });
        return peerHelper;
    }

    // ---- AppConfig (can_edit_factcheck + factcheck_length_limit + hash) ----------------------------

    [RequiresMongoDbFact]
    public async Task GetAppConfig_sets_can_edit_factcheck_per_user_and_invalidates_hash_on_grant_or_revoke()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var factCheckService = new FactCheckService(mongo.Database);
        var appConfigHelper = new AppConfigHelper();
        var handler = new GetAppConfigHandler(
            appConfigHelper,
            Mock.Of<IEmojiSoundAppConfigBuilder>(),
            Mock.Of<ITranscriptionAppConfigBuilder>(),
            Mock.Of<IPremiumPurchaseGate>(),
            Mock.Of<IStarsPurchaseGate>(),
            Mock.Of<IStarsSubscriptionSuggestionService>(),
            Mock.Of<IUserAppService>(),
            Mock.Of<IDismissedSuggestionAppService>(),
            factCheckService);

        static Dictionary<string, IJSONValue> Values(TAppConfig cfg) =>
            ((TJsonObject)cfg.Config).Value.OfType<TJsonObjectValue>().ToDictionary(v => v.Key, v => v.Value);

        // Normal user gets can_edit_factcheck = false and factcheck_length_limit = 1024
        var normalCfg = (await InvokeCoreAsync(handler, Input(NormalUserId), new RequestGetAppConfig { Hash = 0 }))
            .ShouldBeOfType<TAppConfig>();
        var normalValues = Values(normalCfg);
        normalValues["can_edit_factcheck"].ShouldBeOfType<TJsonBool>().Value.ShouldBeFalse();
        normalValues["factcheck_length_limit"].ShouldBeOfType<TJsonNumber>().Value.ShouldBe(1024);

        // Grant CheckerId fact-checker permissions
        await mongo.Database.GetCollection<BsonDocument>(FactCheckHelper.EditorsCollectionName).InsertOneAsync(
            new BsonDocument
            {
                ["_id"] = CheckerId,
                ["UserId"] = CheckerId,
                ["Enabled"] = true,
                ["CanEditFactcheck"] = true,
                ["Country"] = "de",
            });

        var checkerCfg = (await InvokeCoreAsync(handler, Input(CheckerId), new RequestGetAppConfig { Hash = 0 }))
            .ShouldBeOfType<TAppConfig>();
        var checkerValues = Values(checkerCfg);
        checkerValues["can_edit_factcheck"].ShouldBeOfType<TJsonBool>().Value.ShouldBeTrue();
        checkerCfg.Hash.ShouldNotBe(normalCfg.Hash);

        // Quoting the fact-checker's hash yields AppConfigNotModified
        (await InvokeCoreAsync(handler, Input(CheckerId), new RequestGetAppConfig { Hash = checkerCfg.Hash }))
            .ShouldBeOfType<TAppConfigNotModified>();

        // Quoting the old non-checker hash yields the updated TAppConfig
        (await InvokeCoreAsync(handler, Input(CheckerId), new RequestGetAppConfig { Hash = normalCfg.Hash }))
            .ShouldBeOfType<TAppConfig>();

        // Bots never receive can_edit_factcheck = true even if accidentally listed
        await mongo.Database.GetCollection<BsonDocument>(FactCheckHelper.EditorsCollectionName).InsertOneAsync(
            new BsonDocument { ["_id"] = BotId, ["Enabled"] = true, ["CanEditFactcheck"] = true });
        var botCfg = (await InvokeCoreAsync(handler, Input(BotId), new RequestGetAppConfig { Hash = 0 }))
            .ShouldBeOfType<TAppConfig>();
        Values(botCfg)["can_edit_factcheck"].ShouldBeOfType<TJsonBool>().Value.ShouldBeFalse();
    }

    // ---- Text validation, UTF-16 limit, entities, Country & Hash -----------------------------------

    [Fact]
    public void PrepareFactCheckText_validates_empty_utf16_limit_and_filters_entities()
    {
        // Empty / whitespace / null -> MESSAGE_EMPTY
        Should.Throw<RpcException>(() => FactCheckHelper.PrepareFactCheckText(null))
            .RpcError.Message.ShouldBe("MESSAGE_EMPTY");
        Should.Throw<RpcException>(() => FactCheckHelper.PrepareFactCheckText(new TTextWithEntities { Text = "   \n\t ", Entities = [] }))
            .RpcError.Message.ShouldBe("MESSAGE_EMPTY");

        // 1024 Cyrillic characters (2048 UTF-8 bytes) MUST succeed under UTF-16 limit!
        var cyrillic1024 = new string('Я', 1024);
        var okCyrillic = FactCheckHelper.PrepareFactCheckText(new TTextWithEntities { Text = cyrillic1024, Entities = [] });
        okCyrillic.Text.Length.ShouldBe(1024);

        // 1025 characters -> INPUT_TEXT_TOO_LONG
        Should.Throw<RpcException>(() => FactCheckHelper.PrepareFactCheckText(
                new TTextWithEntities { Text = new string('A', 1025), Entities = [] }))
            .RpcError.Message.ShouldBe("INPUT_TEXT_TOO_LONG");

        // Unsafe URL scheme -> ENTITY_BOUNDS_INVALID
        Should.Throw<RpcException>(() => FactCheckHelper.PrepareFactCheckText(new TTextWithEntities
        {
            Text = "Click here",
            Entities = [new TMessageEntityTextUrl { Offset = 0, Length = 5, Url = "javascript:alert(1)" }]
        })).RpcError.Message.ShouldBe("ENTITY_BOUNDS_INVALID");

        // Supported entities (Bold, Italic, TextUrl) survive; unsupported/input-only entities are stripped
        var prepared = FactCheckHelper.PrepareFactCheckText(new TTextWithEntities
        {
            Text = "Bold Italic Link Code Mention",
            Entities =
            [
                new TMessageEntityBold { Offset = 0, Length = 4 },
                new TMessageEntityItalic { Offset = 5, Length = 6 },
                new TMessageEntityTextUrl { Offset = 12, Length = 4, Url = "https://t.me/channel/1" },
                new TMessageEntityCode { Offset = 17, Length = 4 },
                new TInputMessageEntityMentionName { Offset = 22, Length = 7, UserId = new TInputUser { UserId = 1 } },
            ]
        });
        prepared.Entities.Count.ShouldBe(3);
        prepared.Entities[0].ShouldBeOfType<TMessageEntityBold>();
        prepared.Entities[1].ShouldBeOfType<TMessageEntityItalic>();
        prepared.Entities[2].ShouldBeOfType<TMessageEntityTextUrl>().Url.ShouldBe("https://t.me/channel/1");
    }

    [Fact]
    public void Country_normalization_hash_sensitivity_and_empty_sentinel_wire_roundtrip()
    {
        FactCheckHelper.NormalizeCountryCode("ru").ShouldBe("RU");
        FactCheckHelper.NormalizeCountryCode("  de ").ShouldBe("DE");
        FactCheckHelper.NormalizeCountryCode("").ShouldBe(FactCheckHelper.DefaultCountryCode);
        FactCheckHelper.NormalizeCountryCode("RUS").ShouldBe(FactCheckHelper.DefaultCountryCode);
        FactCheckHelper.NormalizeCountryCode("12").ShouldBe(FactCheckHelper.DefaultCountryCode);

        var bytes = "sample"u8.ToArray();
        var hashUs = FactCheckHelper.ComputeHash(BroadcastChannelId, 5, "US", bytes);
        var hashRu = FactCheckHelper.ComputeHash(BroadcastChannelId, 5, "RU", bytes);
        hashUs.ShouldNotBe(0);
        hashRu.ShouldNotBe(0);
        hashUs.ShouldNotBe(hashRu);

        // Empty sentinel must serialize with Flags == 0 and Hash == 0
        var empty = FactCheckHelper.CreateEmptyFactCheck();
        var writer = new ArrayBufferWriter<byte>();
        empty.Serialize(writer);
        ReadOnlyMemory<byte> mem = writer.WrittenMemory;
        var decoded = mem.Read<IFactCheck>().ShouldBeOfType<TFactCheck>();
        decoded.Flags.ShouldBe(0);
        decoded.NeedCheck.ShouldBeFalse();
        decoded.Country.ShouldBeNull();
        decoded.Text.ShouldBeNull();
        decoded.Hash.ShouldBe(0);

        // Safe BSON reads survive BsonNull without throwing InvalidCastException
        var docWithNulls = new BsonDocument
        {
            ["Country"] = BsonNull.Value,
            ["Hash"] = BsonNull.Value,
            ["Text"] = BsonNull.Value,
        };
        var fc = FactCheckHelper.ToFactCheck(docWithNulls, needCheck: false);
        fc.Country.ShouldBe(FactCheckHelper.DefaultCountryCode);
        fc.Hash.ShouldNotBe(0);
        fc.Text.ShouldNotBeNull();
    }

    [Fact]
    public void CanMessageHaveFactCheck_accepts_eligible_media_and_rejects_ineligible_messages()
    {
        FactCheckHelper.CanMessageHaveFactCheck(MockMessage(BroadcastChannelId, 1, media: null)).ShouldBeTrue();
        FactCheckHelper.CanMessageHaveFactCheck(MockMessage(BroadcastChannelId, 2, media: new TMessageMediaWebPage { Webpage = new TWebPageEmpty() })).ShouldBeTrue();
        FactCheckHelper.CanMessageHaveFactCheck(MockMessage(BroadcastChannelId, 3, media: new TMessageMediaPhoto())).ShouldBeTrue();
        FactCheckHelper.CanMessageHaveFactCheck(MockMessage(BroadcastChannelId, 4, media: new TMessageMediaDocument
        {
            Document = new TDocument { Attributes = [new TDocumentAttributeVideo { RoundMessage = false }] }
        })).ShouldBeTrue();

        // Rejected types
        FactCheckHelper.CanMessageHaveFactCheck(MockMessage(BroadcastChannelId, 5, sendMessageType: SendMessageType.MessageService)).ShouldBeFalse();
        FactCheckHelper.CanMessageHaveFactCheck(MockMessage(BroadcastChannelId, 6, fromScheduled: true)).ShouldBeFalse();
        FactCheckHelper.CanMessageHaveFactCheck(MockMessage(BroadcastChannelId, 7, isQuickReply: true)).ShouldBeFalse();
        FactCheckHelper.CanMessageHaveFactCheck(MockMessage(BroadcastChannelId, 8, suggestedPost: new TSuggestedPost())).ShouldBeFalse();
        FactCheckHelper.CanMessageHaveFactCheck(MockMessage(BroadcastChannelId, 9, media: new TMessageMediaPoll
        {
            Poll = new TPoll { Question = new TTextWithEntities { Text = "Q", Entities = [] }, Answers = [] },
            Results = new TPollResults()
        })).ShouldBeFalse();
        FactCheckHelper.CanMessageHaveFactCheck(MockMessage(BroadcastChannelId, 10, media: new TMessageMediaDice { Emoticon = "🎲", Value = 4 })).ShouldBeFalse();
        FactCheckHelper.CanMessageHaveFactCheck(MockMessage(BroadcastChannelId, 11, media: new TMessageMediaDocument
        {
            Document = new TDocument { Attributes = [new TDocumentAttributeSticker { Alt = "😀", Stickerset = new TInputStickerSetEmpty() }] }
        })).ShouldBeFalse();
        FactCheckHelper.CanMessageHaveFactCheck(MockMessage(BroadcastChannelId, 12, media: new TMessageMediaDocument
        {
            Document = new TDocument { Attributes = [new TDocumentAttributeVideo { RoundMessage = true }] }
        })).ShouldBeFalse();
        FactCheckHelper.CanMessageHaveFactCheck(MockMessage(BroadcastChannelId, 13, media: new TMessageMediaPaidMedia { StarsAmount = 10, ExtendedMedia = [] })).ShouldBeFalse();
    }

    // ---- EditFactCheckHandler & DeleteFactCheckHandler + PTS/Durable Updates/Discussion Push -------

    [RequiresMongoDbFact]
    public async Task EditFactCheck_and_DeleteFactCheck_persist_country_allocate_pts_save_durable_updates_and_push_to_channel_and_discussion()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await mongo.Database.GetCollection<BsonDocument>(FactCheckHelper.EditorsCollectionName).InsertOneAsync(
            new BsonDocument
            {
                ["_id"] = CheckerId,
                ["UserId"] = CheckerId,
                ["Enabled"] = true,
                ["CanEditFactcheck"] = true,
                ["Country"] = "ru",
            });

        var channel = MockChannel(BroadcastChannelId, broadcast: true, userName: "news", linkedChatId: DiscussionGroupId);
        var postMessage = MockMessage(BroadcastChannelId, 42, editDate: 1_700_000_123, pts: 10);
        var discussionPost = MockMessage(
            DiscussionGroupId,
            77,
            post: false,
            pts: 5,
            fwdHeader: new MessageFwdHeader
            {
                FromId = new Peer(PeerType.Channel, BroadcastChannelId),
                ChannelPost = 42,
                Date = 1_700_000_000,
            });

        var peerHelper = CreatePeerHelper();
        var accessHashHelper = new Mock<IAccessHashHelper2>();
        var channelAppService = new Mock<IChannelAppService>();
        channelAppService.Setup(c => c.GetAsync((long?)BroadcastChannelId)).ReturnsAsync(channel);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(q => q.ProcessAsync(It.Is<GetMessageByIdQuery>(x => x.Id == MessageId.Create(BroadcastChannelId, 42).Value), It.IsAny<CancellationToken>()))
            .ReturnsAsync(postMessage);
        queryProcessor.Setup(q => q.ProcessAsync(It.Is<GetDiscussionMessageQuery>(x => x.GetDiscussionMessageFromPostChannel && x.SavedFromPeerId == BroadcastChannelId && x.SavedFromMessageId == 42), It.IsAny<CancellationToken>()))
            .ReturnsAsync(discussionPost);

        var nextPts = new Dictionary<long, int> { [BroadcastChannelId] = 50, [DiscussionGroupId] = 80 };
        long nextGlobalSeq = 500;
        var idGenerator = new Mock<IIdGenerator>();
        idGenerator.Setup(g => g.NextIdAsync(IdType.Pts, It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IdType _, long id, int _, CancellationToken _) => ++nextPts[id]);
        idGenerator.Setup(g => g.NextLongIdAsync(IdType.GlobalSeqNo, It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++nextGlobalSeq);

        var ptsHelper = new Mock<IPtsHelper>();
        var publishedCommands = new List<object>();
        var commandBus = new Mock<ICommandBus>();
        commandBus.Setup(b => b.PublishAsync(It.IsAny<ICommand<UpdatesAggregate, UpdatesId, IExecutionResult>>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<UpdatesAggregate, UpdatesId, IExecutionResult>, CancellationToken>((cmd, _) => publishedCommands.Add(cmd))
            .ReturnsAsync(ExecutionResult.Success());
        commandBus.Setup(b => b.PublishAsync(It.IsAny<ICommand<PtsAggregate, PtsId, IExecutionResult>>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<PtsAggregate, PtsId, IExecutionResult>, CancellationToken>((cmd, _) => publishedCommands.Add(cmd))
            .ReturnsAsync(ExecutionResult.Success());

        var pushed = new List<(Peer Peer, IObject Data, long? ExcludeAuthKeyId, int Pts)>();
        var sender = new Mock<IObjectMessageSender>();
        sender.Setup(s => s.PushMessageToPeerAsync(
                It.IsAny<Peer>(), It.IsAny<IObject>(), It.IsAny<long?>(), It.IsAny<long?>(),
                It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int?>(),
                It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()))
            .Callback<Peer, IObject, long?, long?, long?, long?, int, int?, long, PushData?, List<long>?>(
                (p, d, exAuth, _, _, _, pts, _, _, _, _) => pushed.Add((p, d, exAuth, pts)))
            .Returns(Task.CompletedTask);

        var converter = CreateMessageConverter(mongo.Database);
        var publisher = new FactCheckUpdatePublisher(
            commandBus.Object,
            idGenerator.Object,
            ptsHelper.Object,
            queryProcessor.Object,
            converter,
            sender.Object,
            NullLogger<FactCheckUpdatePublisher>.Instance);
        var factCheckService = new FactCheckService(mongo.Database);

        var editHandler = new EditFactCheckHandler(
            peerHelper.Object,
            accessHashHelper.Object,
            channelAppService.Object,
            queryProcessor.Object,
            factCheckService,
            publisher,
            mongo.Database);

        var editReq = new RequestEditFactCheck
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId, AccessHash = 123 },
            MsgId = 42,
            Text = new TTextWithEntities
            {
                Text = "Verified context",
                Entities = [new TMessageEntityBold { Offset = 0, Length = 8 }]
            }
        };

        var editResult = (await InvokeCoreAsync(editHandler, Input(CheckerId, permAuthKeyId: 777), editReq))
            .ShouldBeOfType<TUpdates>();

        editResult.Updates.Count.ShouldBe(1);
        var callerEdit = editResult.Updates[0].ShouldBeOfType<TUpdateEditChannelMessage>();
        callerEdit.Pts.ShouldBe(51); // newly allocated, NOT stale messageReadModel.Pts (10)!
        callerEdit.PtsCount.ShouldBe(1);
        var callerMsg = callerEdit.Message.ShouldBeOfType<TMessage>();
        callerMsg.EditDate.ShouldBe(1_700_000_123); // untouched
        var fc = callerMsg.Factcheck.ShouldBeOfType<TFactCheck>();
        fc.NeedCheck.ShouldBeFalse();
        fc.Country.ShouldBe("RU");
        fc.Hash.ShouldNotBe(0);
        ((TTextWithEntities)fc.Text!).Text.ShouldBe("Verified context");
        ((TTextWithEntities)fc.Text!).Entities.Count.ShouldBe(1);

        // Durable updates & PTS updates emitted for both broadcast channel and linked discussion group
        publishedCommands.OfType<CreateUpdatesCommand>().Count(c => c.OwnerPeerId == BroadcastChannelId && c.Pts == 51).ShouldBe(1);
        publishedCommands.OfType<UpdatePtsCommand>().Count(c => c.PeerId == BroadcastChannelId && c.NewPts == 51).ShouldBe(1);
        publishedCommands.OfType<CreateUpdatesCommand>().Count(c => c.OwnerPeerId == DiscussionGroupId && c.Pts == 81).ShouldBe(1);
        publishedCommands.OfType<UpdatePtsCommand>().Count(c => c.PeerId == DiscussionGroupId && c.NewPts == 81).ShouldBe(1);

        // Live pushes sent to channel (excluding caller's PermAuthKeyId) and discussion group
        pushed.Count.ShouldBe(2);
        pushed[0].Peer.PeerId.ShouldBe(BroadcastChannelId);
        pushed[0].ExcludeAuthKeyId.ShouldBe(777);
        pushed[0].Pts.ShouldBe(51);
        pushed[1].Peer.PeerId.ShouldBe(DiscussionGroupId);
        pushed[1].Pts.ShouldBe(81);

        // Now delete the fact-check
        publishedCommands.Clear();
        pushed.Clear();

        var deleteHandler = new DeleteFactCheckHandler(
            peerHelper.Object,
            accessHashHelper.Object,
            channelAppService.Object,
            queryProcessor.Object,
            factCheckService,
            publisher,
            mongo.Database);

        var deleteReq = new RequestDeleteFactCheck
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId, AccessHash = 123 },
            MsgId = 42,
        };

        var deleteResult = (await InvokeCoreAsync(deleteHandler, Input(CheckerId, permAuthKeyId: 777), deleteReq))
            .ShouldBeOfType<TUpdates>();
        var deleteEdit = deleteResult.Updates.Single().ShouldBeOfType<TUpdateEditChannelMessage>();
        deleteEdit.Pts.ShouldBe(52);
        deleteEdit.Message.ShouldBeOfType<TMessage>().Factcheck.ShouldBeNull();
        pushed.Count.ShouldBe(2);

        // Second delete is idempotent: empty Updates, no new PTS, no push
        publishedCommands.Clear();
        pushed.Clear();
        var secondDelete = (await InvokeCoreAsync(deleteHandler, Input(CheckerId, permAuthKeyId: 777), deleteReq))
            .ShouldBeOfType<TUpdates>();
        secondDelete.Updates.Count.ShouldBe(0);
        publishedCommands.ShouldBeEmpty();
        pushed.ShouldBeEmpty();
    }

    [RequiresMongoDbFact]
    public async Task EditFactCheck_enforces_checker_bot_broadcast_private_access_and_message_type()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await mongo.Database.GetCollection<BsonDocument>(FactCheckHelper.EditorsCollectionName).InsertOneAsync(
            new BsonDocument { ["_id"] = CheckerId, ["Enabled"] = true, ["CanEditFactcheck"] = true, ["Country"] = "US" });

        var peerHelper = CreatePeerHelper();
        var channelAppService = new Mock<IChannelAppService>();
        channelAppService.Setup(c => c.GetAsync((long?)SupergroupId))
            .ReturnsAsync(MockChannel(SupergroupId, broadcast: false, userName: "group"));
        channelAppService.Setup(c => c.GetAsync((long?)PrivateBroadcastId))
            .ReturnsAsync(MockChannel(PrivateBroadcastId, broadcast: true, userName: null, creatorId: NormalUserId));
        channelAppService.Setup(c => c.GetAsync((long?)BroadcastChannelId))
            .ReturnsAsync(MockChannel(BroadcastChannelId, broadcast: true, userName: "pub"));

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(q => q.ProcessAsync(It.Is<GetMessageByIdQuery>(x => x.Id == MessageId.Create(BroadcastChannelId, 9).Value), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockMessage(BroadcastChannelId, 9, sendMessageType: SendMessageType.MessageService));

        var handler = new EditFactCheckHandler(
            peerHelper.Object,
            Mock.Of<IAccessHashHelper2>(),
            channelAppService.Object,
            queryProcessor.Object,
            new FactCheckService(mongo.Database),
            Mock.Of<IFactCheckUpdatePublisher>(),
            mongo.Database);

        var text = new TTextWithEntities { Text = "Context", Entities = [] };

        // Bot -> BOT_METHOD_INVALID
        (await Should.ThrowAsync<RpcException>(() => InvokeCoreAsync(handler, Input(BotId), new RequestEditFactCheck
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId },
            MsgId = 1,
            Text = text
        }))).RpcError.Message.ShouldBe("BOT_METHOD_INVALID");

        // Non-checker -> CHAT_ACTION_FORBIDDEN
        (await Should.ThrowAsync<RpcException>(() => InvokeCoreAsync(handler, Input(NormalUserId), new RequestEditFactCheck
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId },
            MsgId = 1,
            Text = text
        }))).RpcError.Message.ShouldBe("CHAT_ACTION_FORBIDDEN");

        // Private user chat -> PEER_ID_INVALID
        (await Should.ThrowAsync<RpcException>(() => InvokeCoreAsync(handler, Input(CheckerId), new RequestEditFactCheck
        {
            Peer = new TInputPeerUser { UserId = NormalUserId },
            MsgId = 1,
            Text = text
        }))).RpcError.Message.ShouldBe("PEER_ID_INVALID");

        // Supergroup (non-broadcast) -> PEER_ID_INVALID
        (await Should.ThrowAsync<RpcException>(() => InvokeCoreAsync(handler, Input(CheckerId), new RequestEditFactCheck
        {
            Peer = new TInputPeerChannel { ChannelId = SupergroupId },
            MsgId = 1,
            Text = text
        }))).RpcError.Message.ShouldBe("PEER_ID_INVALID");

        // Private broadcast channel without membership -> CHANNEL_PRIVATE
        (await Should.ThrowAsync<RpcException>(() => InvokeCoreAsync(handler, Input(CheckerId), new RequestEditFactCheck
        {
            Peer = new TInputPeerChannel { ChannelId = PrivateBroadcastId },
            MsgId = 1,
            Text = text
        }))).RpcError.Message.ShouldBe("CHANNEL_PRIVATE");

        // Service message -> MESSAGE_ID_INVALID
        (await Should.ThrowAsync<RpcException>(() => InvokeCoreAsync(handler, Input(CheckerId), new RequestEditFactCheck
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId },
            MsgId = 9,
            Text = text
        }))).RpcError.Message.ShouldBe("MESSAGE_ID_INVALID");
    }

    // ---- GetFactCheckHandler (positional 1:1, empty sentinels, forwarded posts, privacy) -----------

    [RequiresMongoDbFact]
    public async Task GetFactCheck_returns_strict_positional_1to1_vector_resolves_forwards_and_enforces_privacy()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await FactCheckHelper.UpsertAsync(
            mongo.Database,
            BroadcastChannelId,
            10,
            new TTextWithEntities { Text = "Official note", Entities = [] },
            "GB",
            CheckerId,
            1_700_000_000);

        var peerHelper = CreatePeerHelper();
        var channelAppService = new Mock<IChannelAppService>();
        channelAppService.Setup(c => c.GetAsync((long?)BroadcastChannelId))
            .ReturnsAsync(MockChannel(BroadcastChannelId, broadcast: true, userName: "pub"));
        channelAppService.Setup(c => c.GetAsync((long?)PrivateBroadcastId))
            .ReturnsAsync(MockChannel(PrivateBroadcastId, broadcast: true, userName: null, creatorId: CheckerId));

        var fwdInDm = MockMessage(
            ownerPeerId: NormalUserId,
            messageId: 301,
            toPeerType: PeerType.User,
            toPeerId: CheckerId,
            post: false,
            fwdHeader: new MessageFwdHeader
            {
                FromId = new Peer(PeerType.Channel, BroadcastChannelId),
                ChannelPost = 10,
                Date = 1_700_000_000,
            });
        var otherDmMsg = MockMessage(
            ownerPeerId: NormalUserId,
            messageId: 302,
            toPeerType: PeerType.User,
            toPeerId: 9_999_999, // DIFFERENT peer -> must NOT leak when querying CheckerId!
            post: false,
            fwdHeader: new MessageFwdHeader
            {
                FromId = new Peer(PeerType.Channel, BroadcastChannelId),
                ChannelPost = 10,
                Date = 1_700_000_000,
            });

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(q => q.ProcessAsync(It.Is<GetMessagesQuery>(x => x.OwnerPeerId == NormalUserId), It.IsAny<CancellationToken>()))
            .ReturnsAsync([fwdInDm, otherDmMsg]);
        queryProcessor.Setup(q => q.ProcessAsync(It.Is<GetMessagesQuery>(x => x.OwnerPeerId == BroadcastChannelId), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var handler = new GetFactCheckHandler(
            peerHelper.Object,
            Mock.Of<IAccessHashHelper2>(),
            channelAppService.Object,
            Mock.Of<IChatInvitePeekService>(),
            queryProcessor.Object,
            mongo.Database);

        // 1. Strict 1:1 positional response on broadcast channel with mixed existing/missing/duplicate IDs
        var channelVec = (await InvokeCoreAsync(handler, Input(NormalUserId), new RequestGetFactCheck
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId },
            MsgId = [999, 10, 888, 10],
        })).ShouldBeOfType<TVector<IFactCheck>>();

        channelVec.Count.ShouldBe(4);
        var empty0 = channelVec[0].ShouldBeOfType<TFactCheck>();
        empty0.Hash.ShouldBe(0);
        empty0.NeedCheck.ShouldBeFalse();
        empty0.Country.ShouldBeNull();
        empty0.Text.ShouldBeNull();

        var hit1 = channelVec[1].ShouldBeOfType<TFactCheck>();
        hit1.NeedCheck.ShouldBeFalse();
        hit1.Country.ShouldBe("GB");
        hit1.Hash.ShouldNotBe(0);
        ((TTextWithEntities)hit1.Text!).Text.ShouldBe("Official note");

        channelVec[2].ShouldBeOfType<TFactCheck>().Hash.ShouldBe(0);
        channelVec[3].ShouldBeOfType<TFactCheck>().Hash.ShouldBe(hit1.Hash);

        // 2. Forwarded post in private chat resolves source channel's fact-check, while msg from another DM does not leak
        var dmVec = (await InvokeCoreAsync(handler, Input(NormalUserId), new RequestGetFactCheck
        {
            Peer = new TInputPeerUser { UserId = CheckerId },
            MsgId = [301, 302],
        })).ShouldBeOfType<TVector<IFactCheck>>();

        dmVec.Count.ShouldBe(2);
        dmVec[0].ShouldBeOfType<TFactCheck>().Country.ShouldBe("GB");
        dmVec[0].ShouldBeOfType<TFactCheck>().Hash.ShouldBe(hit1.Hash);
        dmVec[1].ShouldBeOfType<TFactCheck>().Hash.ShouldBe(0);

        // 3. Private broadcast channel without membership -> CHANNEL_PRIVATE
        (await Should.ThrowAsync<RpcException>(() => InvokeCoreAsync(handler, Input(NormalUserId), new RequestGetFactCheck
        {
            Peer = new TInputPeerChannel { ChannelId = PrivateBroadcastId },
            MsgId = [10],
        }))).RpcError.Message.ShouldBe("CHANNEL_PRIVATE");

        // 4. Bot -> BOT_METHOD_INVALID
        (await Should.ThrowAsync<RpcException>(() => InvokeCoreAsync(handler, Input(BotId), new RequestGetFactCheck
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId },
            MsgId = [10],
        }))).RpcError.Message.ShouldBe("BOT_METHOD_INVALID");
    }

    // ---- MessageConverterService (batch, single readModel, MessageItem, forwarded, bot omission) ---

    [RequiresMongoDbFact]
    public async Task MessageConverterService_attaches_need_check_factcheck_across_batch_single_item_and_forwarded_paths_and_omits_for_bots()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var doc = await FactCheckHelper.UpsertAsync(
            mongo.Database,
            BroadcastChannelId,
            55,
            new TTextWithEntities { Text = "Check note", Entities = [] },
            "FR",
            CheckerId,
            1_700_000_000);
        var expectedHash = FactCheckHelper.GetInt64(doc, "Hash");

        var converter = CreateMessageConverter(mongo.Database);
        var channelPost = MockMessage(BroadcastChannelId, 55);
        var forwardedPost = MockMessage(
            ownerPeerId: DiscussionGroupId,
            messageId: 88,
            post: false,
            fwdHeader: new MessageFwdHeader
            {
                FromId = new Peer(PeerType.Channel, BroadcastChannelId),
                ChannelPost = 55,
                Date = 1_700_000_000,
            });

        // Batch ToMessageList
        var batch = converter.ToMessageList(NormalUserId, [channelPost, forwardedPost], null, null, null, 222);
        batch.Count.ShouldBe(2);
        foreach (var m in batch.Cast<TMessage>())
        {
            var fc = m.Factcheck.ShouldBeOfType<TFactCheck>();
            fc.NeedCheck.ShouldBeTrue();
            fc.Country.ShouldBeNull();
            fc.Text.ShouldBeNull();
            fc.Hash.ShouldBe(expectedHash);
        }

        // Single ToMessage(IMessageReadModel) (previously dropped Factcheck!)
        var single = converter.ToMessage(NormalUserId, channelPost, layer: 222).ShouldBeOfType<TMessage>();
        single.Factcheck.ShouldBeOfType<TFactCheck>().Hash.ShouldBe(expectedHash);
        single.Factcheck!.NeedCheck.ShouldBeTrue();

        // Single ToMessage(MessageItem) (used by EditMessage / Forward / Updates)
        var editedItem = new MessageItem(
            new Peer(PeerType.Channel, BroadcastChannelId),
            new Peer(PeerType.Channel, BroadcastChannelId),
            new Peer(PeerType.User, NormalUserId),
            NormalUserId,
            MessageId: 55,
            Message: "Edited body",
            Date: 1_700_000_000,
            RandomId: 1L,
            IsOut: false,
            Post: true);
        var editedMsg = converter.ToMessage(NormalUserId, editedItem, layer: 222).ShouldBeOfType<TMessage>();
        editedMsg.Factcheck.ShouldBeOfType<TFactCheck>().Hash.ShouldBe(expectedHash);
        editedMsg.Factcheck!.NeedCheck.ShouldBeTrue();

        // Bots receive Factcheck == null
        var botMsg = converter.ToMessage(BotId, channelPost, layer: 222).ShouldBeOfType<TMessage>();
        botMsg.Factcheck.ShouldBeNull();
        var botEdited = converter.ToMessage(BotId, editedItem, layer: 222).ShouldBeOfType<TMessage>();
        botEdited.Factcheck.ShouldBeNull();
    }

    // ---- Cleanup & CommandServer Routing -----------------------------------------------------------

    [RequiresMongoDbFact]
    public async Task Deletion_cleanup_removes_factchecks_for_deleted_messages_and_deleted_channel()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var text = new TTextWithEntities { Text = "Note", Entities = [] };
        await FactCheckHelper.UpsertAsync(mongo.Database, BroadcastChannelId, 1, text, "US", CheckerId, 1);
        await FactCheckHelper.UpsertAsync(mongo.Database, BroadcastChannelId, 2, text, "US", CheckerId, 1);
        await FactCheckHelper.UpsertAsync(mongo.Database, BroadcastChannelId, 3, text, "US", CheckerId, 1);

        await FactCheckHelper.DeleteManyAsync(mongo.Database, BroadcastChannelId, [1, 2]);
        (await FactCheckHelper.FindAsync(mongo.Database, BroadcastChannelId, 1)).ShouldBeNull();
        (await FactCheckHelper.FindAsync(mongo.Database, BroadcastChannelId, 2)).ShouldBeNull();
        (await FactCheckHelper.FindAsync(mongo.Database, BroadcastChannelId, 3)).ShouldNotBeNull();

        var cleanup = new ChannelDeletionCleanupService(mongo.Database);
        await cleanup.CleanupDeletedChannelAsync(BroadcastChannelId);
        (await FactCheckHelper.FindAsync(mongo.Database, BroadcastChannelId, 3)).ShouldBeNull();
    }

    [Fact]
    public async Task EditFactCheck_and_DeleteFactCheck_are_registered_for_CommandServer_routing()
    {
        ObjectIdConsts.CommandServerHandlers.ContainsKey(0x0589ee75u).ShouldBeTrue();
        ObjectIdConsts.CommandServerHandlers.ContainsKey(0xd1da940cu).ShouldBeTrue();

        var forwarded = new List<MessengerCommandDataReceivedEvent>();
        var eventBus = new Mock<IEventBus>();
        eventBus.Setup(b => b.PublishAsync(It.IsAny<MessengerCommandDataReceivedEvent>(), It.IsAny<string?>()))
            .Callback<MessengerCommandDataReceivedEvent, string?>((e, _) => forwarded.Add(e))
            .Returns(Task.CompletedTask);

        var qsHandler = new MessengerEventHandler(
            Mock.Of<IMessageQueueProcessor<MessengerQueryDataReceivedEvent>>(),
            null!,
            Mock.Of<MyTelegram.Messenger.QueryServer.Services.IFileDownloadLaneRouter>(),
            Mock.Of<IUserAccessHashKeyCache>(),
            Mock.Of<MyTelegram.Messenger.QueryServer.Services.IPushOnlineFilter>(),
            eventBus.Object,
            NullLogger<MessengerEventHandler>.Instance);

        foreach (var ctorId in new[] { 0x0589ee75u, 0xd1da940cu })
        {
            await qsHandler.HandleEventAsync(new MessengerQueryDataReceivedEvent(
                "c", ConnectionType.Generic, Guid.NewGuid(), ctorId, CheckerId, 1, 1, 2, 3, ReadOnlyMemory<byte>.Empty, 222, 0, DeviceType.Desktop, "127.0.0.1", 1, 1));
        }

        forwarded.Select(e => e.ObjectId).ShouldBe([0x0589ee75u, 0xd1da940cu]);
    }

    // ---- Stale Channel Pts Fix (discovered during live E2E) ----------------------------------------

    [Fact]
    public void GetHistoryConverterService_uses_authoritative_pts_for_target_channel_ignoring_foreign_channels()
    {
        var userConverter = new Mock<IUserConverterService>();
        userConverter.Setup(x => x.ToUserList(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IReadOnlyCollection<IUserReadModel>>(),
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>?>(), It.IsAny<IReadOnlyCollection<IContactReadModel>?>(),
                It.IsAny<IReadOnlyCollection<IPrivacyReadModel>?>(), It.IsAny<int>()))
            .Returns([]);
        var chatConverter = new Mock<IChatConverterService>();
        chatConverter.Setup(x => x.ToChannelList(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IReadOnlyCollection<IChannelReadModel>>(),
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>?>(), It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>?>(),
                It.IsAny<IReadOnlyCollection<long>?>(), It.IsAny<int>()))
            .Returns([]);
        var messageConverter = new Mock<IMessageConverterService>();
        messageConverter.Setup(x => x.ToMessageList(It.IsAny<long>(), It.IsAny<IReadOnlyCollection<IMessageReadModel>>(),
                It.IsAny<IReadOnlyCollection<IPollReadModel>?>(), It.IsAny<IReadOnlyCollection<IPollAnswerVoterReadModel>?>(),
                It.IsAny<IReadOnlyCollection<IUserReactionReadModel>?>(), It.IsAny<int>()))
            .Returns([new TMessage { Id = 1, PeerId = new TPeerChannel { ChannelId = BroadcastChannelId }, Message = "x", Date = 1 }]);

        var svc = new GetHistoryConverterService(
            userConverter.Object,
            chatConverter.Object,
            messageConverter.Object,
            Mock.Of<IMinConstructorReducer>());

        // Foreign forwarded-from channel appears FIRST in ChannelList with a huge PTS (999),
        // while target channel has stale ChannelReadModel.Pts = 6 and authoritative output.Pts = 10.
        var foreignChannel = new Mock<IChannelReadModel>();
        foreignChannel.SetupGet(c => c.ChannelId).Returns(999_999_999L);
        foreignChannel.SetupGet(c => c.Pts).Returns(999);

        var targetChannel = new Mock<IChannelReadModel>();
        targetChannel.SetupGet(c => c.ChannelId).Returns(BroadcastChannelId);
        targetChannel.SetupGet(c => c.Pts).Returns(6);

        var msg = MockMessage(BroadcastChannelId, 1, toPeerType: PeerType.Channel, toPeerId: BroadcastChannelId, pts: 6);
        var output = new GetMessageOutput(
            [foreignChannel.Object, targetChannel.Object],
            [], [], [], [], [msg], [], [], [], null, null, [],
            hasMoreData: false, isSearchGlobal: false, pts: 10, selfUserId: NormalUserId, limit: 20, offsetInfo: null);

        var res = svc.ToMessages(Input(NormalUserId), output, layer: 222).ShouldBeOfType<TChannelMessages>();
        res.Pts.ShouldBe(10);
    }

    [Fact]
    public void DialogConverterService_overrides_stale_channel_pts_with_authoritative_channel_pts_map()
    {
        var userConverter = new Mock<IUserConverterService>();
        userConverter.Setup(x => x.ToUserList(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IReadOnlyCollection<IUserReadModel>>(),
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>?>(), It.IsAny<IReadOnlyCollection<IContactReadModel>?>(),
                It.IsAny<IReadOnlyCollection<IPrivacyReadModel>?>(), It.IsAny<int>()))
            .Returns([]);
        var chatConverter = new Mock<IChatConverterService>();
        chatConverter.Setup(x => x.ToChannelList(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IReadOnlyCollection<IChannelReadModel>>(),
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>?>(), It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>?>(),
                It.IsAny<IReadOnlyCollection<long>?>(), It.IsAny<int>()))
            .Returns([]);
        var msgConverter = new Mock<IMessageConverterService>();
        msgConverter.Setup(x => x.ToMessageList(It.IsAny<long>(), It.IsAny<IReadOnlyCollection<IMessageReadModel>>(),
                It.IsAny<IReadOnlyCollection<IPollReadModel>?>(), It.IsAny<IReadOnlyCollection<IPollAnswerVoterReadModel>?>(),
                It.IsAny<IReadOnlyCollection<IUserReactionReadModel>?>(), It.IsAny<int>()))
            .Returns([]);

        var notifyConverter = new Mock<IPeerNotifySettingsConverter>();
        notifyConverter.Setup(x => x.ToPeerNotifySettings(It.IsAny<PeerNotifySettings>()))
            .Returns(new TPeerNotifySettings());
        var notifyLayered = new Mock<ILayeredService<IPeerNotifySettingsConverter>>();
        notifyLayered.Setup(x => x.GetConverter(It.IsAny<int>())).Returns(notifyConverter.Object);

        var dialogConverter = new Mock<IDialogConverter>();
        dialogConverter.Setup(x => x.ToDialog(It.IsAny<IDialogReadModel>(), It.IsAny<IChannelReadModel?>(), It.IsAny<IPeerNotifySettings>()))
            .Returns<IDialogReadModel, IChannelReadModel?, IPeerNotifySettings>((d, c, n) => new TDialog
            {
                Peer = new TPeerChannel { ChannelId = d.ToPeerId },
                Pts = c?.Pts,
                NotifySettings = n
            });
        var dialogLayered = new Mock<ILayeredService<IDialogConverter>>();
        dialogLayered.Setup(x => x.GetConverter(It.IsAny<int>())).Returns(dialogConverter.Object);

        var svc = new DialogConverterService(
            userConverter.Object,
            chatConverter.Object,
            msgConverter.Object,
            Mock.Of<ILayeredService<IDraftMessageConverter>>(),
            notifyLayered.Object,
            dialogLayered.Object);

        var dialogRm = new Mock<IDialogReadModel>();
        dialogRm.SetupGet(d => d.ToPeerType).Returns(PeerType.Channel);
        dialogRm.SetupGet(d => d.ToPeerId).Returns(BroadcastChannelId);

        var channelRm = new Mock<IChannelReadModel>();
        channelRm.SetupGet(c => c.ChannelId).Returns(BroadcastChannelId);
        channelRm.SetupGet(c => c.Pts).Returns(6);

        var output = new GetDialogOutput(
            NormalUserId, [dialogRm.Object], [], [], [], [], [channelRm.Object], [], [], [], null, null, [], limit: 20)
        {
            ChannelPtsByChannelId = new Dictionary<long, int> { [BroadcastChannelId] = 10 }
        };

        var result = svc.ToDialogs(Input(NormalUserId), output, layer: 222).ShouldBeOfType<TDialogs>();
        result.Dialogs.Single().ShouldBeOfType<TDialog>().Pts.ShouldBe(10);
    }

    [RequiresMongoDbFact]
    public async Task Ex_member_who_left_private_broadcast_channel_gets_ChannelPrivate_in_GetFactCheck()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await FactCheckHelper.UpsertAsync(mongo.Database, PrivateBroadcastId, 7,
            new TTextWithEntities { Text = "Private fact-check", Entities = [] }, "US", CheckerId, 1_700_000_000);

        var leftMember = new Mock<IChannelMemberReadModel>();
        leftMember.SetupGet(m => m.ChannelId).Returns(PrivateBroadcastId);
        leftMember.SetupGet(m => m.UserId).Returns(NormalUserId);
        leftMember.SetupGet(m => m.Left).Returns(true);
        leftMember.SetupGet(m => m.Kicked).Returns(false);

        var peerHelper = CreatePeerHelper();
        var channelAppService = new Mock<IChannelAppService>();
        channelAppService.Setup(c => c.GetAsync((long?)PrivateBroadcastId))
            .ReturnsAsync(MockChannel(PrivateBroadcastId, broadcast: true, userName: null, creatorId: CheckerId));

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(q => q.ProcessAsync(
                It.Is<GetChannelMemberByUserIdQuery>(x => x.ChannelId == PrivateBroadcastId && x.UserId == NormalUserId),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(leftMember.Object);

        var handler = new GetFactCheckHandler(
            peerHelper.Object,
            Mock.Of<IAccessHashHelper2>(),
            channelAppService.Object,
            Mock.Of<IChatInvitePeekService>(),
            queryProcessor.Object,
            mongo.Database);

        var ex = await Should.ThrowAsync<RpcException>(() => InvokeCoreAsync(handler, Input(NormalUserId), new RequestGetFactCheck
        {
            Peer = new TInputPeerChannel { ChannelId = PrivateBroadcastId, AccessHash = 123 },
            MsgId = [7],
        }));
        ex.RpcError.Message.ShouldBe("CHANNEL_PRIVATE");
    }
}
