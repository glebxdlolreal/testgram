using EventFlow;
using EventFlow.Queries;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Domain.Shared;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Business;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Documents;
using MyTelegram.Messenger.Services.Entities;
using MyTelegram.Messenger.Services.Gifs;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.TopPeers;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Extensions;
using MyTelegram.Schema.Messages;
using MyTelegram.Services.Extensions;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Bots;

public sealed class InlineBotMongoFixture : IDisposable
{
    private readonly EmbeddedMongoServer? _server =
        EmbeddedMongoServer.MongoAvailable ? EmbeddedMongoServer.Start() : null;

    public IMongoDatabase CreateDatabase()
    {
        if (_server == null)
        {
            throw new InvalidOperationException("mongod is not available.");
        }

        return _server.Client.GetDatabase($"inline_bot_test_{Guid.NewGuid():N}");
    }

    public void Dispose() => _server?.Dispose();
}

public class InlineBotMessageEditingTests(InlineBotMongoFixture mongoFixture) : IClassFixture<InlineBotMongoFixture>
{
    private const long BotUserId = 600000000701;
    private const long OtherBotUserId = 600000000702;
    private const long RegularUserId = 2010701;
    private const long TargetUserId = 2010702;
    private const long ChannelId = 1000000701;

    [Theory]
    [InlineData(null, null)]
    [InlineData(321, null)]
    [InlineData(null, 123)]
    public void Inline_identifiers_round_trip_between_servers(int? guest, int? result)
    {
        var serializer = new SendWebViewMessageCommandEventDataSerializer();
        var writer = new System.Buffers.ArrayBufferWriter<byte>();
        var request = new SendWebViewMessageCommandEvent(RegularUserId, 0, 237, new Peer(PeerType.User, TargetUserId),
            "Message", 42, SendMessageType.Text, MessageType.Text, ViaBotId: BotUserId,
            ReplyRequestInfo: CreateInput(RegularUserId).ToRequestInfo(), GuestInlineId: guest, BotInlineId: result);
        serializer.Serialize(writer, request);
        var sent = serializer.Deserialize(writer.WrittenMemory);
        Assert.Equal(guest, sent.GuestInlineId);
        Assert.Equal(result, sent.BotInlineId);
        Assert.Equal(request.ReplyRequestInfo!.RequestId, sent.ReplyRequestInfo!.RequestId);

        writer.Clear();
        var body = new StoredRichMessage([1, 2, 3], RegularUserId);
        serializer.Serialize(writer, request with { RichMessage = body });
        var rich = serializer.Deserialize(writer.WrittenMemory);
        Assert.Equal(guest, rich.GuestInlineId);
        Assert.Equal(result, rich.BotInlineId);
        Assert.Equal(body.Data, rich.RichMessage!.Data);
        Assert.Equal(body.EncryptionOwnerId, rich.RichMessage.EncryptionOwnerId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Inline_invert_media_survives_command_event_serialization(bool invertMedia)
    {
        var serializer = new SendWebViewMessageCommandEventDataSerializer();
        var writer = new System.Buffers.ArrayBufferWriter<byte>();
        var request = new SendWebViewMessageCommandEvent(RegularUserId, 0, 237,
            new Peer(PeerType.User, TargetUserId), "Widget", 42, SendMessageType.Media, MessageType.Text,
            ReplyRequestInfo: CreateInput(RegularUserId).ToRequestInfo(),
            InlineOptions: new InlineSendOptions(0, null, null, invertMedia));

        serializer.Serialize(writer, request);
        var sent = serializer.Deserialize(writer.WrittenMemory);

        Assert.Equal(invertMedia, sent.InlineOptions!.InvertMedia);
        Assert.Equal(request.ReplyRequestInfo!.RequestId, sent.ReplyRequestInfo!.RequestId);
    }

    [Fact]
    public void Legacy_inline_options_payload_defaults_invert_media_to_false()
    {
        var serializer = new SendWebViewMessageCommandEventDataSerializer();
        var writer = new System.Buffers.ArrayBufferWriter<byte>();
        var request = new SendWebViewMessageCommandEvent(RegularUserId, 0, 237,
            new Peer(PeerType.User, TargetUserId), "Widget", 42, SendMessageType.Media, MessageType.Text,
            ReplyRequestInfo: CreateInput(RegularUserId).ToRequestInfo(),
            InlineOptions: new InlineSendOptions(0, new byte[] { 1, 2, 3 }, null));

        serializer.Serialize(writer, request);
        var legacyPayload = writer.WrittenMemory[..^1];
        var sent = serializer.Deserialize(legacyPayload);

        Assert.False(sent.InlineOptions!.InvertMedia);
        Assert.Equal(new byte[] { 1, 2, 3 }, sent.InlineOptions.QuickReplyShortcut);
    }

    [Fact]
    public async Task Business_callback_uses_the_checked_dialog_and_the_connected_owners_copy()
    {
        var input = CreateInput(RegularUserId);
        var request = new RequestGetBotCallbackAnswer
        {
            Peer = new TInputPeerUser { UserId = TargetUserId }, MsgId = 99, Data = new byte[] { 1 }
        };
        var peer = new Peer(PeerType.User, TargetUserId);
        var peers = new Mock<IPeerHelper>();
        peers.Setup(p => p.GetPeer(request.Peer, RegularUserId)).Returns(peer);
        var inbox = Mock.Of<IMessageReadModel>(m => m.OwnerPeerId == RegularUserId && m.SenderUserId == TargetUserId &&
            m.ToPeerId == TargetUserId && m.ToPeerType == PeerType.User && m.MessageId == 99 && m.SenderMessageId == 17 &&
            m.ViaBusinessBotId == BotUserId);
        var access = new Mock<IAiMessageAccess>();
        access.Setup(a => a.ReadAsync(input, request.Peer, It.Is<IList<int>>(ids => ids.Single() == 99)))
            .ReturnsAsync((peer, new List<IMessageReadModel> { inbox }));
        var original = Mock.Of<IMessageReadModel>(m => m.OwnerPeerId == TargetUserId && m.SenderUserId == TargetUserId &&
            m.ToPeerId == RegularUserId && m.ToPeerType == PeerType.User && m.MessageId == 17 && m.ViaBusinessBotId == BotUserId);
        Mock.Get(original).SetupGet(m => m.ReplyMarkup2).Returns(new TReplyInlineMarkup { Rows = [] });
        var queries = new Mock<IQueryProcessor>(MockBehavior.Strict);
        queries.Setup(q => q.ProcessAsync(new GetMessageByIdQuery(MessageId.Create(TargetUserId, 17).Value), It.IsAny<CancellationToken>()))
            .ReturnsAsync(original);
        var connections = new Mock<IBusinessConnectionStore>();
        var connection = new BusinessConnection(TargetUserId, BotUserId, "current", new(true, true, true, true, false, []),
            [], BusinessBotRightsItem.None, 123);
        connections.Setup(c => c.GetByUserAsync(TargetUserId)).ReturnsAsync(connection);
        var converter = new Mock<IMessageConverterService>();
        converter.Setup(c => c.ToMessage(TargetUserId, original, null, null, null)).Returns(new TMessageEmpty { Id = 17 });
        var sent = new List<IUpdate>();
        var sender = new Mock<IBotUpdatesSender>(MockBehavior.Strict);
        sender.Setup(s => s.SendQueryAndWaitAsync("pending_callback_queries", It.IsAny<long>(), BotUserId,
            It.Is<TUpdateBusinessBotCallbackQuery>(u => u.UserId == RegularUserId && u.ConnectionId == "current" && u.Message.Id == 17),
            It.Is<BsonDocument>(d => d["msg_id"] == 99 && d["peer_id"] == TargetUserId), null))
            .Callback<string, long, long, IUpdate, BsonDocument?, TimeSpan?>((_, _, _, update, _, _) => sent.Add(update))
            .ReturnsAsync(new BotQueryResult(true, null, new BsonDocument("message", "OK")));
        var handler = new GetBotCallbackAnswerHandler(null!, null!, peers.Object, null!, null!, queries.Object, sender.Object,
            connections.Object, converter.Object, access.Object, null!, null!, null!, null!);
        Assert.Equal("OK", Unwrap<TBotCallbackAnswer>(await handler.HandleAsync(input, request)).Message);
        Mock.Get(original).SetupGet(m => m.ViaBusinessBotId).Returns(OtherBotUserId);
        var mismatch = await Assert.ThrowsAsync<RpcException>(() => handler.HandleAsync(input, request));
        Assert.Equal("MESSAGE_ID_INVALID", mismatch.RpcError.Message);
        Mock.Get(original).SetupGet(m => m.ViaBusinessBotId).Returns(BotUserId);
        connections.Setup(c => c.GetByUserAsync(TargetUserId)).ReturnsAsync(connection with { BotId = OtherBotUserId });
        var disconnected = await Assert.ThrowsAsync<RpcException>(() => handler.HandleAsync(input, request));
        Assert.Equal("BOT_INVALID", disconnected.RpcError.Message);
        Assert.Single(sent);
    }

    [RequiresMongoDbFact]
    public async Task Concurrent_first_callbacks_share_a_single_mapping_and_check_destination_type()
    {
        var db = mongoFixture.CreateDatabase();
        var store = new InlineBotMessageStore(db);
        var source = Mock.Of<IMessageReadModel>(m => m.MessageId == 17 && m.SenderUserId == BotUserId &&
            m.OwnerPeerId == BotUserId && m.ToPeerId == RegularUserId && m.ToPeerType == PeerType.User);
        var ids = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => store.GetCallbackIdAsync(BotUserId, source, 3)));
        Assert.All(ids, id => Assert.Equal(ids[0].ToBytes(), id.ToBytes()));
        Assert.Equal(1L, await db.GetCollection<BsonDocument>(InlineBotMessageStore.CollectionName).CountDocumentsAsync(new BsonDocument()));
        Mock.Get(source).SetupGet(m => m.ToPeerType).Returns(PeerType.Channel);
        await Assert.ThrowsAsync<RpcException>(() => store.GetCallbackIdAsync(BotUserId, source, 3));
        Mock.Get(source).SetupGet(m => m.BotInlineId).Returns(ids[0].Id);
        await Assert.ThrowsAsync<RpcException>(() => store.GetCallbackIdAsync(BotUserId, source, 3));
    }

    [RequiresMongoDbFact]
    public async Task Callback_uses_sender_number_and_reuses_the_inline_id_for_the_same_message()
    {
        var db = mongoFixture.CreateDatabase();
        var store = new InlineBotMessageStore(db);
        var states = db.GetCollection<BsonDocument>("botfather-bot-state");
        var filter = new BsonDocument("BotUserId", BotUserId);
        await states.InsertOneAsync(new BsonDocument("BotUserId", BotUserId));
        var peer = new Peer(PeerType.User, BotUserId);
        var peers = new Mock<IPeerHelper>();
        peers.Setup(p => p.GetPeer(It.IsAny<IInputPeer>(), RegularUserId)).Returns(peer);
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(q => q.ProcessAsync(new GetUserByIdQuery(BotUserId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IUserReadModel>(u => u.Bot && u.UserId == BotUserId));
        var pressed = Mock.Of<IMessageReadModel>(m => m.SenderUserId == BotUserId && m.SenderMessageId == 17 && m.MessageId == 99);
        var access = new Mock<IAiMessageAccess>();
        access.Setup(a => a.ReadAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputPeer>(), It.IsAny<IList<int>>()))
            .ReturnsAsync((peer, new List<IMessageReadModel> { pressed }));
        var original = Mock.Of<IMessageReadModel>(m => m.MessageId == 17 && m.SenderUserId == BotUserId &&
            m.OwnerPeerId == BotUserId && m.ToPeerId == RegularUserId && m.ToPeerType == PeerType.User);
        Mock.Get(original).SetupGet(m => m.ReplyMarkup2).Returns(new TReplyInlineMarkup
        {
            Rows = [new TKeyboardInlineButtonRow { Buttons = [new TKeyboardInlineButton
                { Text = "Go", Type = new TInlineButtonTypeCallback { Data = new byte[] { 1 } } }] }]
        });
        queries.Setup(q => q.ProcessAsync(new GetMessageByIdQuery(MessageId.Create(BotUserId, 17).Value), It.IsAny<CancellationToken>()))
            .ReturnsAsync(original);
        var sender = new Mock<IBotUpdatesSender>();
        var sent = new List<IUpdate>();
        sender.Setup(s => s.SendQueryAndWaitAsync("pending_callback_queries", It.IsAny<long>(), BotUserId, It.IsAny<IUpdate>(),
            It.IsAny<BsonDocument>(), null))
            .Callback<string, long, long, IUpdate, BsonDocument?, TimeSpan?>((_, _, _, update, _, _) => sent.Add(update))
            .ReturnsAsync(new BotQueryResult(true, null, new BsonDocument("message", "OK")));
        var channels = new Mock<IChannelAppService>();
        var handler = new GetBotCallbackAnswerHandler(null!, null!, peers.Object, db, null!, queries.Object, sender.Object,
            null!, null!, access.Object, store, channels.Object, Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions { ThisDcId = 3 }), null!);
        IInputPeer target = new TInputPeerUser { UserId = BotUserId };
        async Task<IUpdate> Press(string mode)
        {
            await states.UpdateOneAsync(filter, Builders<BsonDocument>.Update.Set("InlineCallbackMode", mode));
            var result = await handler.HandleAsync(CreateInput(RegularUserId), new RequestGetBotCallbackAnswer
                { Peer = target, MsgId = 99, Data = new byte[] { 1 } });
            Assert.Equal("OK", Unwrap<TBotCallbackAnswer>(result).Message);
            return sent.Last();
        }
        foreach (var mode in new[] { "", "auto" })
        {
            var normal = Assert.IsType<TUpdateBotCallbackQuery>(await Press(mode));
            Assert.Equal(17, normal.MsgId);
            Assert.Equal(RegularUserId, Assert.IsType<TPeerUser>(normal.Peer).UserId);
        }
        var first = Assert.IsType<TUpdateInlineBotCallbackQuery>(await Press("inline"));
        var second = Assert.IsType<TUpdateInlineBotCallbackQuery>(await Press("inline"));
        var id = Assert.IsType<TInputBotInlineMessageID64>(first.MsgId);
        Assert.Equal(3, id.DcId);
        Assert.Equal(first.MsgId.ToBytes(), second.MsgId.ToBytes());
        Assert.Equal(17, (await store.GetAsync(id.Id))!.MessageId);
        Mock.Get(original).SetupGet(m => m.ToPeerId).Returns(TargetUserId);
        var error = await Assert.ThrowsAsync<RpcException>(() => Press("inline"));
        Assert.Equal("MESSAGE_ID_INVALID", error.RpcError.Message);
        Assert.Equal(4, sent.Count);

        target = new TInputPeerChannel { ChannelId = ChannelId };
        var group = new Peer(PeerType.Channel, ChannelId);
        peers.Setup(p => p.GetPeer(target, RegularUserId)).Returns(group);
        var post = Mock.Of<IMessageReadModel>(m => m.SenderUserId == BotUserId && m.MessageId == 99 &&
            m.OwnerPeerId == ChannelId && m.ToPeerType == PeerType.Channel && m.ToPeerId == ChannelId);
        Mock.Get(post).SetupGet(m => m.ReplyMarkup2).Returns(original.ReplyMarkup2);
        access.Setup(a => a.ReadAsync(It.IsAny<IRequestInput>(), target, It.IsAny<IList<int>>()))
            .ReturnsAsync((group, new List<IMessageReadModel> { post }));
        var channel = Mock.Of<IChannelReadModel>(c => c.ChannelId == ChannelId);
        channels.Setup(c => c.GetAsync((long?)ChannelId)).ReturnsAsync(channel);
        channels.Setup(c => c.HasReadAccessAsync(BotUserId, channel)).ReturnsAsync(true);
        Assert.IsType<TUpdateBotCallbackQuery>(await Press("auto"));
        channels.Setup(c => c.HasReadAccessAsync(BotUserId, channel)).ReturnsAsync(false);
        var hidden = Assert.IsType<TUpdateInlineBotCallbackQuery>(await Press("auto"));
        Assert.Equal(ChannelId, Assert.IsType<TInputBotInlineMessageID64>(hidden.MsgId).OwnerId);
        Assert.IsType<TUpdateBotCallbackQuery>(await Press(""));
    }

    [Fact]
    public void Decode_Handles_InputBotInlineMessageID64_Legacy32_And_Invalid()
    {
        var id64 = new TInputBotInlineMessageID64
        {
            DcId = 2,
            OwnerId = RegularUserId,
            Id = 42,
            AccessHash = 987654321L
        };

        var decoded64 = InlineBotMessageStore.Decode(id64);
        decoded64.Valid.ShouldBeTrue();
        decoded64.IsLegacy.ShouldBeFalse();
        decoded64.OwnerId.ShouldBe(RegularUserId);
        decoded64.InlineMessageId.ShouldBe(42);
        decoded64.AccessHash.ShouldBe(987654321L);

        var packed = (RegularUserId << 32) | 77u;
        var id32 = new TInputBotInlineMessageID
        {
            DcId = 2,
            Id = packed,
            AccessHash = 123456789L
        };

        var decoded32 = InlineBotMessageStore.Decode(id32);
        decoded32.Valid.ShouldBeTrue();
        decoded32.IsLegacy.ShouldBeTrue();
        decoded32.OwnerId.ShouldBe(RegularUserId);
        decoded32.InlineMessageId.ShouldBe(77);
        decoded32.AccessHash.ShouldBe(123456789L);

        InlineBotMessageStore.Decode(null).Valid.ShouldBeFalse();
        InlineBotMessageStore.Decode(new TInputBotInlineMessageID64 { Id = 0 }).Valid.ShouldBeFalse();
    }

    [RequiresMongoDbFact]
    public async Task InlineBotMessageStore_Registers_Persists_Updates_And_TracksClaimedIds()
    {
        var db = mongoFixture.CreateDatabase();
        var store = new InlineBotMessageStore(db);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var id1 = await store.RegisterAsync(BotUserId, RegularUserId, PeerType.User, TargetUserId, 0, RegularUserId, (int)now, dcId: 3);
        var id2 = await store.RegisterAsync(BotUserId, ChannelId, PeerType.Channel, ChannelId, 105, RegularUserId, (int)now, dcId: 0);

        id1.Id.ShouldBe(1);
        id1.DcId.ShouldBe(3);
        id1.OwnerId.ShouldBe(RegularUserId);
        id1.AccessHash.ShouldNotBe(0);

        id2.Id.ShouldBe(2);
        id2.DcId.ShouldBe(2); // fallback default DC
        id2.OwnerId.ShouldBe(ChannelId);
        id2.AccessHash.ShouldNotBe(0);

        var rec1 = await store.GetAsync(id1.Id);
        rec1.ShouldNotBeNull();
        rec1!.BotUserId.ShouldBe(BotUserId);
        rec1.OwnerPeerId.ShouldBe(RegularUserId);
        rec1.ToPeerType.ShouldBe(PeerType.User);
        rec1.ToPeerId.ShouldBe(TargetUserId);
        rec1.MessageId.ShouldBe(0);
        rec1.SenderUserId.ShouldBe(RegularUserId);
        rec1.AccessHash.ShouldBe(id1.AccessHash);

        await store.UpdateMessageIdAsync(id1.Id, 55);
        var updated = await store.GetAsync(id1.Id);
        updated!.MessageId.ShouldBe(55);

        var claimed = await store.GetClaimedMessageIdsAsync(RegularUserId, TargetUserId, BotUserId);
        claimed.ShouldBe([55]);

        (await store.GetAsync(9999)).ShouldBeNull();
        (await store.GetAsync(0)).ShouldBeNull();
    }

    [RequiresMongoDbFact]
    public async Task SendInlineBotResultHandler_Registers_InlineMessageId_And_Populates_UpdateBotInlineSend_MsgId()
    {
        var db = mongoFixture.CreateDatabase();
        var store = new InlineBotMessageStore(db);
        const long queryId = 555111222L;
        var states = db.GetCollection<BsonDocument>("botfather-bot-state");
        await states.InsertOneAsync(new BsonDocument { { "BotUserId", BotUserId }, { "InlineEnabled", true }, { "InlineFeedback", 1 } });

        var inlineResults = new TVector<IInputBotInlineResult>
        {
            new TInputBotInlineResult
            {
                Id = "res-1",
                Type = "article",
                Title = "Hello",
                SendMessage = new TInputBotInlineMessageText
                {
                    Message = "Initial inline text",
                    ReplyMarkup = new TReplyInlineMarkup
                    {
                        Rows =
                        [
                            new TKeyboardInlineButtonRow
                            {
                                Buttons = [new TKeyboardInlineButton { Text = "Click", Type = new TInlineButtonTypeCallback { Data = System.Text.Encoding.UTF8.GetBytes("cb_1") } }]
                            }
                        ]
                    }
                }
            }
        };

        await db.GetCollection<BsonDocument>("inline_bot_results").InsertOneAsync(new BsonDocument
        {
            ["query_id"] = queryId,
            ["user_id"] = RegularUserId,
            ["bot_id"] = BotUserId,
            ["query"] = "test query",
            ["expires_at"] = (int)DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(),
            ["input_results"] = new BsonBinaryData(inlineResults.ToBytes())
        });

        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.GetPeer(It.IsAny<IInputPeer>(), RegularUserId))
            .Returns(new Peer(PeerType.User, TargetUserId));

        IUpdate? pushedUpdate = null;
        var botUpdatesSender = new Mock<IBotUpdatesSender>();
        botUpdatesSender.Setup(b => b.PushUpdateToBotAsync(BotUserId, It.IsAny<IUpdate>(), It.IsAny<IList<IUser>?>(), It.IsAny<IList<IChat>?>()))
            .Callback<long, IUpdate, IList<IUser>?, IList<IChat>?>((_, u, _, _) => pushedUpdate = u)
            .Returns(Task.CompletedTask);

        var mediaResolver = new Mock<IInlineResultMediaResolver>();
        mediaResolver.Setup(m => m.ResolveSendMediaAsync(RegularUserId, It.IsAny<IInputBotInlineResult>(), It.IsAny<int>()))
            .ReturnsAsync((IMessageMedia?)null);

        var events = new Mock<IEventBus>();
        SendWebViewMessageCommandEvent? published = null;
        events.Setup(bus => bus.PublishAsync(It.IsAny<SendWebViewMessageCommandEvent>(), null))
            .Callback<SendWebViewMessageCommandEvent, string?>((message, _) => published = message).Returns(Task.CompletedTask);
        var handler = new SendInlineBotResultHandler(
            db,
            peerHelper.Object,
            Mock.Of<IMediaHelper>(),
            mediaResolver.Object,
            Mock.Of<ISentGifProcessor>(),
            botUpdatesSender.Object,
            Mock.Of<ITopPeerUsageRecorder>(),
            Mock.Of<IChannelAppService>(),
            Mock.Of<IUserAppService>(),
            Mock.Of<IQueryProcessor>(),
            Mock.Of<IBoostService>(),
            Mock.Of<IBlockCacheAppService>(),
            events.Object,
            CreateRichService(),
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(),
            store,
            Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions { ThisDcId = 2 }));

        await handler.HandleAsync(CreateInput(RegularUserId), new RequestSendInlineBotResult
        {
            Peer = new TInputPeerUser { UserId = TargetUserId, AccessHash = 1 },
            QueryId = queryId,
            Id = "res-1",
            RandomId = 999001L
        });

        var inlineSend = pushedUpdate.ShouldBeOfType<TUpdateBotInlineSend>();
        inlineSend.UserId.ShouldBe(RegularUserId);
        inlineSend.Query.ShouldBe("test query");
        inlineSend.Id.ShouldBe("res-1");

        var msgId64 = inlineSend.MsgId.ShouldBeOfType<TInputBotInlineMessageID64>();
        msgId64.DcId.ShouldBe(2);
        msgId64.OwnerId.ShouldBe(RegularUserId);
        msgId64.Id.ShouldBeGreaterThan(0);
        msgId64.AccessHash.ShouldNotBe(0);
        Assert.Equal(msgId64.Id, published!.BotInlineId);

        var stored = await store.GetAsync(msgId64.Id);
        stored.ShouldNotBeNull();
        stored!.BotUserId.ShouldBe(BotUserId);
        stored.OwnerPeerId.ShouldBe(RegularUserId);
        stored.ToPeerType.ShouldBe(PeerType.User);
        stored.ToPeerId.ShouldBe(TargetUserId);
        stored.AccessHash.ShouldBe(msgId64.AccessHash);

        var body = new TRichMessage
        {
            Blocks = [new TPageBlockHeading1 { Text = new TTextPlain { Text = "Heading" } }],
            Photos = [], Documents = []
        };
        var richResult = new TInputBotInlineResult
        {
            Id = "rich", Type = "article",
            SendMessage = new TInputBotInlineMessageRichMessage
            {
                RichMessage = new TInputRichMessageMarkdown { Markdown = "# Heading" },
                ReplyMarkup = ((TInputBotInlineMessageText)inlineResults[0].SendMessage).ReplyMarkup
            }
        };
        var preview = InlineResultConverter.ToBotInlineResult(richResult, richMessage: body)!;
        preview.SendMessage.ShouldBeOfType<TBotInlineMessageRichMessage>();
        await db.GetCollection<BsonDocument>("inline_bot_results").InsertOneAsync(new BsonDocument
        {
            ["query_id"] = queryId + 1, ["bot_id"] = BotUserId, ["user_id"] = RegularUserId,
            ["input_results"] = new TVector<IInputBotInlineResult>(richResult).ToBytes(),
            ["results"] = new TVector<IBotInlineResult>(preview).ToBytes()
        });
        published = null;
        var selection = new RequestSendInlineBotResult
        {
            Peer = new TInputPeerUser { UserId = TargetUserId, AccessHash = 1 },
            QueryId = queryId + 1, Id = "rich", RandomId = 999003
        };
        var wrongUser = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(TargetUserId), selection));
        wrongUser.RpcError.Message.ShouldBe("INLINE_RESULT_EXPIRED");
        published.ShouldBeNull();
        await handler.HandleAsync(CreateInput(RegularUserId), selection);
        published!.RichMessage!.Data.ShouldBe(body.ToBytes());
        published.ReplyMarkupBytes.ShouldNotBeEmpty();
        published.BotInlineId.ShouldNotBeNull();

        await states.UpdateOneAsync(new BsonDocument("BotUserId", BotUserId), Builders<BsonDocument>.Update.Set("InlineFeedback", 0));
        pushedUpdate = null;
        await handler.HandleAsync(CreateInput(RegularUserId), new RequestSendInlineBotResult
        {
            Peer = new TInputPeerUser { UserId = TargetUserId, AccessHash = 1 },
            QueryId = queryId,
            Id = "res-1",
            RandomId = 999002L
        });
        pushedUpdate.ShouldBeNull();
        var bound = Assert.IsType<int>(published!.BotInlineId);
        Assert.NotEqual(msgId64.Id, bound);
        var source = Mock.Of<IMessageReadModel>(m => m.SenderUserId == RegularUserId && m.OwnerPeerId == RegularUserId &&
            m.MessageId == 33 && m.ToPeerId == TargetUserId && m.ToPeerType == PeerType.User && m.BotInlineId == bound && m.ViaBotId == BotUserId);
        await store.UpdateMessageIdAsync(bound, 33);
        Assert.Equal(bound, (await store.GetCallbackIdAsync(BotUserId, source, 2)).Id);
        await Assert.ThrowsAsync<RpcException>(() => store.GetCallbackIdAsync(OtherBotUserId, source, 2));
    }

    [RequiresMongoDbFact]
    public async Task EditInlineBotMessageHandler_Enforces_BotRole_Ownership_And_AccessHash()
    {
        var db = mongoFixture.CreateDatabase();
        var store = new InlineBotMessageStore(db);
        var inlineId = await store.RegisterAsync(BotUserId, RegularUserId, PeerType.User, TargetUserId, 10, RegularUserId, 1_700_000_000);

        var (handler, _, _) = BuildEditHandler(db, store);

        // Non-bot caller -> USER_BOT_REQUIRED
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateInput(RegularUserId),
            new RequestEditInlineBotMessage { Id = inlineId, Message = "updated" })))
            .RpcError.Message.ShouldBe("USER_BOT_REQUIRED");

        // Another bot -> MESSAGE_ID_INVALID
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateInput(OtherBotUserId),
            new RequestEditInlineBotMessage { Id = inlineId, Message = "updated" })))
            .RpcError.Message.ShouldBe("MESSAGE_ID_INVALID");

        // Wrong access hash -> ACCESS_HASH_INVALID
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateInput(BotUserId),
            new RequestEditInlineBotMessage
            {
                Id = new TInputBotInlineMessageID64
                {
                    DcId = inlineId.DcId,
                    OwnerId = inlineId.OwnerId,
                    Id = inlineId.Id,
                    AccessHash = inlineId.AccessHash ^ 1L
                },
                Message = "updated"
            })))
            .RpcError.Message.ShouldBe("ACCESS_HASH_INVALID");

        // Unknown ID -> MESSAGE_ID_INVALID
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateInput(BotUserId),
            new RequestEditInlineBotMessage
            {
                Id = new TInputBotInlineMessageID64 { DcId = 2, OwnerId = RegularUserId, Id = 99999, AccessHash = 1 },
                Message = "updated"
            })))
            .RpcError.Message.ShouldBe("MESSAGE_ID_INVALID");
    }

    [RequiresMongoDbFact]
    public async Task EditInlineBotMessageHandler_Edits_Text_Entities_Markup_NoWebpage_And_LegacyId32()
    {
        var db = mongoFixture.CreateDatabase();
        var store = new InlineBotMessageStore(db);
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var inlineId = await store.RegisterAsync(BotUserId, RegularUserId, PeerType.User, TargetUserId, 10, RegularUserId, now);

        var storedMsg = new Mock<IMessageReadModel>();
        storedMsg.SetupGet(m => m.MessageId).Returns(10);
        storedMsg.SetupGet(m => m.OwnerPeerId).Returns(RegularUserId);
        storedMsg.SetupGet(m => m.ToPeerType).Returns(PeerType.User);
        storedMsg.SetupGet(m => m.ToPeerId).Returns(TargetUserId);
        storedMsg.SetupGet(m => m.SenderUserId).Returns(RegularUserId);
        storedMsg.SetupGet(m => m.ViaBotId).Returns(BotUserId);
        storedMsg.SetupGet(m => m.Message).Returns("Old text");
        storedMsg.SetupGet(m => m.Date).Returns(now);
        storedMsg.SetupGet(m => m.Media2).Returns(new TMessageMediaWebPage
        {
            Webpage = new TWebPageEmpty { Id = 1 }
        });
        storedMsg.SetupGet(m => m.Hashtags).Returns([]);

        var (handler, commandBus, queryProcessor) = BuildEditHandler(db, store, storedMsg.Object);

        EditOutboxMessageCommand? published = null;
        commandBus.Setup(c => c.PublishAsync(It.IsAny<EditOutboxMessageCommand>(), It.IsAny<CancellationToken>()))
            .Callback((global::EventFlow.Commands.ICommand<MessageAggregate, MessageId, global::EventFlow.Aggregates.ExecutionResults.IExecutionResult> cmd, CancellationToken _) =>
                published = (EditOutboxMessageCommand)cmd)
            .ReturnsAsync(global::EventFlow.Aggregates.ExecutionResults.ExecutionResult.Success());

        var newMarkup = new TReplyInlineMarkup
        {
            Rows =
            [
                new TKeyboardInlineButtonRow
                {
                    Buttons = [new TKeyboardInlineButton { Text = "Refresh", Type = new TInlineButtonTypeCallback { Data = System.Text.Encoding.UTF8.GetBytes("refresh_1") } }]
                }
            ]
        };

        var result = Unwrap<IBool>(await handler.HandleAsync(CreateInput(BotUserId), new RequestEditInlineBotMessage
        {
            Id = inlineId,
            Message = "New text",
            NoWebpage = true,
            ReplyMarkup = newMarkup,
            Entities = [new TMessageEntityBold { Offset = 0, Length = 3 }]
        }));

        result.ShouldBeOfType<TBoolTrue>();
        published.ShouldNotBeNull();
        published!.MessageId.ShouldBe(10);
        published.NewMessage.ShouldBe("New text");
        published.RequestInfo.ReqMsgId.ShouldBe(0);
        published.Media.ShouldBeOfType<TMessageMediaEmpty>(); // cleared webpage preview
        published.ReplyMarkup.ShouldBeOfType<TReplyInlineMarkup>();
        published.Entities.ShouldNotBeNull();
        published.Entities!.Count.ShouldBe(1);

        // Legacy 32-bit TInputBotInlineMessageID decoding also succeeds
        published = null;
        var legacyId = new TInputBotInlineMessageID
        {
            DcId = 2,
            Id = (RegularUserId << 32) | (uint)inlineId.Id,
            AccessHash = inlineId.AccessHash
        };

        var legacyRes = Unwrap<IBool>(await handler.HandleAsync(CreateInput(BotUserId), new RequestEditInlineBotMessage
        {
            Id = legacyId,
            Message = "Edited via legacy id"
        }));
        legacyRes.ShouldBeOfType<TBoolTrue>();
        published.ShouldNotBeNull();
        published!.NewMessage.ShouldBe("Edited via legacy id");

        published = null;
        await handler.HandleAsync(CreateInput(BotUserId), new RequestEditInlineBotMessage
        {
            Id = inlineId, NoWebpage = true, Message = "",
            RichMessage = new TInputRichMessageMarkdown { Markdown = "# Updated" }
        });
        published!.RichMessage!.Data.ShouldNotBeEmpty();

        // Invalid button data (> 64 bytes) -> BUTTON_DATA_INVALID
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(BotUserId), new RequestEditInlineBotMessage
        {
            Id = inlineId,
            Message = "Updated",
            ReplyMarkup = new TReplyInlineMarkup
            {
                Rows =
                [
                    new TKeyboardInlineButtonRow
                    {
                        Buttons = [new TKeyboardInlineButton { Text = "Too long", Type = new TInlineButtonTypeCallback { Data = System.Text.Encoding.UTF8.GetBytes(new string('a', 65)) } }]
                    }
                ]
            }
        }))).RpcError.Message.ShouldBe("BUTTON_DATA_INVALID");

        // Identical text/media/markup -> MESSAGE_NOT_MODIFIED
        var plainStored = new Mock<IMessageReadModel>();
        plainStored.SetupGet(m => m.MessageId).Returns(10);
        plainStored.SetupGet(m => m.OwnerPeerId).Returns(RegularUserId);
        plainStored.SetupGet(m => m.ToPeerType).Returns(PeerType.User);
        plainStored.SetupGet(m => m.ToPeerId).Returns(TargetUserId);
        plainStored.SetupGet(m => m.SenderUserId).Returns(RegularUserId);
        plainStored.SetupGet(m => m.ViaBotId).Returns(BotUserId);
        plainStored.SetupGet(m => m.Message).Returns("Same text");
        plainStored.SetupGet(m => m.Date).Returns(now);
        plainStored.SetupGet(m => m.Hashtags).Returns([]);
        queryProcessor.Setup(q => q.ProcessAsync(It.IsAny<GetMessageByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(plainStored.Object);

        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(BotUserId), new RequestEditInlineBotMessage
        {
            Id = inlineId,
            Message = "Same text"
        }))).RpcError.Message.ShouldBe("MESSAGE_NOT_MODIFIED");
    }

    [RequiresMongoDbFact]
    public async Task EditInlineBotMessageHandler_Resolves_AsyncCreatedMessage_WhenStoredMessageIdIsZero()
    {
        var db = mongoFixture.CreateDatabase();
        var store = new InlineBotMessageStore(db);
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var inlineId = await store.RegisterAsync(BotUserId, RegularUserId, PeerType.User, TargetUserId, 0, RegularUserId, now);

        await db.GetCollection<BsonDocument>("eventflow-messagereadmodel").InsertOneAsync(new BsonDocument
        {
            ["_id"] = MessageId.Create(RegularUserId, 88).Value,
            ["OwnerPeerId"] = RegularUserId,
            ["ToPeerId"] = TargetUserId,
            ["SenderUserId"] = RegularUserId,
            ["ViaBotId"] = BotUserId,
            ["MessageId"] = 88,
            ["Date"] = now + 1
        });

        var storedMsg = new Mock<IMessageReadModel>();
        storedMsg.SetupGet(m => m.MessageId).Returns(88);
        storedMsg.SetupGet(m => m.OwnerPeerId).Returns(RegularUserId);
        storedMsg.SetupGet(m => m.ToPeerType).Returns(PeerType.User);
        storedMsg.SetupGet(m => m.ToPeerId).Returns(TargetUserId);
        storedMsg.SetupGet(m => m.SenderUserId).Returns(RegularUserId);
        storedMsg.SetupGet(m => m.ViaBotId).Returns(BotUserId);
        storedMsg.SetupGet(m => m.Message).Returns("Original");
        storedMsg.SetupGet(m => m.Date).Returns(now + 1);
        storedMsg.SetupGet(m => m.Hashtags).Returns([]);

        var (handler, commandBus, _) = BuildEditHandler(db, store, storedMsg.Object);

        EditOutboxMessageCommand? published = null;
        commandBus.Setup(c => c.PublishAsync(It.IsAny<EditOutboxMessageCommand>(), It.IsAny<CancellationToken>()))
            .Callback((global::EventFlow.Commands.ICommand<MessageAggregate, MessageId, global::EventFlow.Aggregates.ExecutionResults.IExecutionResult> cmd, CancellationToken _) =>
                published = (EditOutboxMessageCommand)cmd)
            .ReturnsAsync(global::EventFlow.Aggregates.ExecutionResults.ExecutionResult.Success());

        var res = Unwrap<IBool>(await handler.HandleAsync(CreateInput(BotUserId), new RequestEditInlineBotMessage
        {
            Id = inlineId,
            Message = "Async resolved edit"
        }));

        res.ShouldBeOfType<TBoolTrue>();
        published.ShouldNotBeNull();
        published!.MessageId.ShouldBe(88);
        (await store.GetAsync(inlineId.Id))!.MessageId.ShouldBe(88);
    }

    private static (EditInlineBotMessageHandler Handler, Mock<ICommandBus> CommandBus, Mock<IQueryProcessor> QueryProcessor)
        BuildEditHandler(IMongoDatabase db, IInlineBotMessageStore store, IMessageReadModel? message = null)
    {
        var botModel = new Mock<IUserReadModel>();
        botModel.SetupGet(u => u.UserId).Returns(BotUserId);
        botModel.SetupGet(u => u.Bot).Returns(true);

        var otherBotModel = new Mock<IUserReadModel>();
        otherBotModel.SetupGet(u => u.UserId).Returns(OtherBotUserId);
        otherBotModel.SetupGet(u => u.Bot).Returns(true);

        var userModel = new Mock<IUserReadModel>();
        userModel.SetupGet(u => u.UserId).Returns(RegularUserId);
        userModel.SetupGet(u => u.Bot).Returns(false);

        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(u => u.GetAsync(BotUserId)).ReturnsAsync(botModel.Object);
        userAppService.Setup(u => u.GetAsync(OtherBotUserId)).ReturnsAsync(otherBotModel.Object);
        userAppService.Setup(u => u.GetAsync(RegularUserId)).ReturnsAsync(userModel.Object);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(q => q.ProcessAsync(It.IsAny<GetMessageByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(message);

        var messageAppService = new Mock<IMessageAppService>();
        messageAppService.Setup(m => m.ProcessMessageEntitiesAsync(
                It.IsAny<string?>(), It.IsAny<TVector<IMessageEntity>?>(), It.IsAny<Peer>()))
            .ReturnsAsync((string? _, TVector<IMessageEntity>? ents, Peer _) =>
                new MessageEntityProcessingResult(ents, null));
        messageAppService.Setup(m => m.GetHashtags(It.IsAny<string?>())).Returns([]);

        var commandBus = new Mock<ICommandBus>();
        var options = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MyTelegramMessengerServerOptions());

        var urlAuthService = new Mock<IUrlAuthService>();
        urlAuthService.Setup(u => u.NormalizeAsync(It.IsAny<long>(), It.IsAny<IReplyMarkup?>()))
            .ReturnsAsync((long _, IReplyMarkup? markup) => markup);

        var handler = new EditInlineBotMessageHandler(
            userAppService.Object,
            store,
            queryProcessor.Object,
            db,
            Mock.Of<IMediaHelper>(),
            messageAppService.Object,
            commandBus.Object,
            Mock.Of<IDataEncryptionHelper>(),
            options.Object,
            urlAuthService.Object,
            CreateRichService());

        return (handler, commandBus, queryProcessor);
    }

    private static RichMessageService CreateRichService()
    {
        var config = new Mock<IAppConfigHelper>();
        config.Setup(c => c.GetAppConfig()).Returns(new TJsonObject
        {
            Value = [new TJsonObjectValue { Key = "rich_message_posting", Value = new TJsonString { Value = "enabled" } }]
        });
        var documents = new Mock<IDocumentReader>();
        documents.Setup(d => d.GetAsync(It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<long, IDocumentReadModel>());
        return new RichMessageService(documents.Object, null!, null!, null!, config.Object, null!,
            Mock.Of<IMessageEncryptionHelper>());
    }

    private static T Unwrap<T>(IObject response) where T : class =>
        response is TRpcResult rpc ? (T)rpc.Result : (T)response;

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
