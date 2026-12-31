using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Text.Json;
using EventFlow;
using EventFlow.Queries;
using EventFlow.ReadStores;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Domain.Shared;
using MyTelegram.EventFlow.ReadStores;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Converters.ConverterServices.Messages;
using MyTelegram.Messenger.Handlers;
using MyTelegram.Messenger.Handlers.LatestLayer.Account;
using MyTelegram.Messenger.Handlers.LatestLayer.Channels;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Handlers.LatestLayer.Stories;
using MyTelegram.Messenger.Messenger.Handlers.LatestLayer.Upload;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Folders;
using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Passport;
using MyTelegram.Messenger.Services.Phone;
using MyTelegram.Messenger.Services.SecretChat;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Messenger.Services.Takeout;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.QueryHandlers.MongoDB.Channel;
using MyTelegram.QueryHandlers.MongoDB.Dialog;
using MyTelegram.QueryHandlers.MongoDB.Messaging;
using MyTelegram.ReadModel.Impl;
using MyTelegram.ReadModel.Interfaces;
using MongoMessageReadModel = MyTelegram.ReadModel.MongoDB.MessageReadModel;
using MongoMessageTokenReadModel = MyTelegram.ReadModel.MongoDB.MessageTokenReadModel;
using MongoChannelMemberReadModel = MyTelegram.ReadModel.MongoDB.ChannelMemberReadModel;
using MyTelegram.Schema;
using MyTelegram.Schema.Account;
using MyTelegram.Schema.Channels;
using MyTelegram.Schema.Contacts;
using MyTelegram.Schema.Messages;
using MyTelegram.Schema.Stories;
using MyTelegram.Schema.Upload;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Takeout;

public class TakeoutApiHandlersTests
{
    private const long SelfId = 2_000_001;
    private const long UserBId = 2_000_002;
    private const long ChannelId = 1_000_000_100;
    private const long MegagroupId = 1_000_000_200;
    private const long BotId = MyTelegramConsts.BotUserInitId + 7;

    // ─────────────────────────── Init / Invoke / Finish Lifecycle ───────────────────────────

    [RequiresMongoDbFact]
    public async Task InitTakeoutSessionHandler_creates_session_supersedes_previous_and_validates_file_max_size()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var qp = new Mock<IQueryProcessor>();
        var handler = new InitTakeoutSessionHandler(mongo.Database, qp.Object);

        var negativeEx = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<ITakeout>(handler, SelfId, new RequestInitTakeoutSession
            {
                Files = true,
                FileMaxSize = -1
            }));
        negativeEx.RpcError.Message.ShouldBe("INPUT_CONSTRUCTOR_INVALID");

        var first = (TTakeout)await InvokeAsync<ITakeout>(handler, SelfId, new RequestInitTakeoutSession
        {
            Contacts = true,
            MessageUsers = true,
            Files = true,
            FileMaxSize = 10_000_000
        });
        first.Id.ShouldBeGreaterThan(0);

        var second = (TTakeout)await InvokeAsync<ITakeout>(handler, SelfId, new RequestInitTakeoutSession
        {
            MessageMegagroups = true,
            MessageChannels = true
        });
        second.Id.ShouldBeGreaterThan(0);
        second.Id.ShouldNotBe(first.Id);

        var col = mongo.Database.GetCollection<BsonDocument>("takeout_sessions");
        var firstDoc = await col.Find(Builders<BsonDocument>.Filter.Eq("_id", first.Id)).FirstOrDefaultAsync();
        var secondDoc = await col.Find(Builders<BsonDocument>.Filter.Eq("_id", second.Id)).FirstOrDefaultAsync();

        firstDoc.ShouldNotBeNull();
        firstDoc["Active"].AsBoolean.ShouldBeFalse();
        secondDoc.ShouldNotBeNull();
        secondDoc["Active"].AsBoolean.ShouldBeTrue();
        secondDoc["MessageMegagroups"].AsBoolean.ShouldBeTrue();
        secondDoc["MessageChannels"].AsBoolean.ShouldBeTrue();
        secondDoc["PermAuthKeyId"].AsInt64.ShouldBe(42L);
    }

    [RequiresMongoDbFact]
    public async Task InitTakeoutSessionHandler_enforces_TakeoutInitDelay_for_fresh_multi_session_and_allows_after_expiry()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var freshDevice = MockDevice(42L, now - 60, isActive: true);
        var olderDevice = MockDevice(99L, now - 100_000, isActive: true);

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetDeviceByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([freshDevice, olderDevice]);

        var opts = new Mock<IOptionsMonitor<TakeoutOptions>>();
        opts.SetupGet(o => o.CurrentValue).Returns(new TakeoutOptions
        {
            InitDelaySeconds = 3600,
            SessionFreshnessSeconds = 86400
        });

        var handler = new InitTakeoutSessionHandler(mongo.Database, qp.Object, opts.Object);

        var ex1 = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<ITakeout>(handler, SelfId, new RequestInitTakeoutSession { Contacts = true }));
        ex1.RpcError.ErrorCode.ShouldBe(420);
        ex1.RpcError.Message.ShouldStartWith("TAKEOUT_INIT_DELAY_");

        // Second attempt before expiry still throws 420 TAKEOUT_INIT_DELAY_*
        var ex2 = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<ITakeout>(handler, SelfId, new RequestInitTakeoutSession { Contacts = true }));
        ex2.RpcError.ErrorCode.ShouldBe(420);
        ex2.RpcError.Message.ShouldStartWith("TAKEOUT_INIT_DELAY_");

        // Fast-forward AvailableAt into the past: initialization now succeeds
        await mongo.Database.GetCollection<BsonDocument>("takeout_init_delays").UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("UserId", SelfId),
            Builders<BsonDocument>.Update.Set("AvailableAt", now - 5L));

        var created = (TTakeout)await InvokeAsync<ITakeout>(handler, SelfId, new RequestInitTakeoutSession { Contacts = true });
        created.Id.ShouldBeGreaterThan(0);
    }

    [RequiresMongoDbFact]
    public async Task InvokeWithTakeoutHandler_propagates_all_flags_and_rejects_invalid_or_expired_sessions()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var qp = new Mock<IQueryProcessor>();
        var initHandler = new InitTakeoutSessionHandler(mongo.Database, qp.Object);
        var created = (TTakeout)await InvokeAsync<ITakeout>(initHandler, SelfId, new RequestInitTakeoutSession
        {
            Contacts = true,
            MessageUsers = true,
            MessageChats = true,
            MessageMegagroups = true,
            MessageChannels = true,
            Files = true,
            FileMaxSize = 4_000_000
        });

        TakeoutSessionScope? observed = null;
        var innerHandler = new Mock<IObjectHandler>();
        innerHandler.Setup(h => h.HandleAsync(It.IsAny<IRequestInput>(), It.IsAny<IObject>()))
            .Callback(() => observed = TakeoutContext.CurrentSession)
            .ReturnsAsync(new TBoolTrue());

        var innerQuery = new RequestGetSaved();
        var handlerHelper = new Mock<IHandlerHelper>();
        var handlerOut = innerHandler.Object;
        handlerHelper.Setup(h => h.TryGetHandler(innerQuery.ConstructorId, out handlerOut)).Returns(true);

        var invokeHandler = new InvokeWithTakeoutHandler(handlerHelper.Object, mongo.Database);

        var result = await InvokeAsync<IObject>(invokeHandler, SelfId, new RequestInvokeWithTakeout
        {
            TakeoutId = created.Id,
            Query = innerQuery
        });
        result.ShouldBeOfType<TBoolTrue>();
        observed.ShouldNotBeNull();
        observed!.TakeoutId.ShouldBe(created.Id);
        observed.Contacts.ShouldBeTrue();
        observed.MessageUsers.ShouldBeTrue();
        observed.MessageChats.ShouldBeTrue();
        observed.MessageMegagroups.ShouldBeTrue();
        observed.MessageChannels.ShouldBeTrue();
        observed.Files.ShouldBeTrue();
        observed.FileMaxSize.ShouldBe(4_000_000);
        TakeoutContext.CurrentSession.ShouldBeNull();

        // Wrong user gets TAKEOUT_INVALID
        var wrongUserEx = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IObject>(invokeHandler, UserBId, new RequestInvokeWithTakeout
            {
                TakeoutId = created.Id,
                Query = innerQuery
            }));
        wrongUserEx.RpcError.Message.ShouldBe("TAKEOUT_INVALID");

        // Unknown ID gets TAKEOUT_INVALID
        var unknownEx = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IObject>(invokeHandler, SelfId, new RequestInvokeWithTakeout
            {
                TakeoutId = 999_999_999,
                Query = innerQuery
            }));
        unknownEx.RpcError.Message.ShouldBe("TAKEOUT_INVALID");

        // Finish session then reuse -> TAKEOUT_INVALID
        var otherData = new Mock<ITakeoutOtherDataService>();
        var finishHandler = new FinishTakeoutSessionHandler(mongo.Database, otherData.Object);
        using (TakeoutContext.Enter(new TakeoutSessionScope(created.Id)))
        {
            var finished = await InvokeAsync<IBool>(finishHandler, SelfId, new RequestFinishTakeoutSession { Success = true });
            finished.ShouldBeOfType<TBoolTrue>();
        }
        otherData.Verify(o => o.Invalidate(SelfId, created.Id), Times.Once);

        var finishedEx = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IObject>(invokeHandler, SelfId, new RequestInvokeWithTakeout
            {
                TakeoutId = created.Id,
                Query = innerQuery
            }));
        finishedEx.RpcError.Message.ShouldBe("TAKEOUT_INVALID");
    }

    [RequiresMongoDbFact]
    public async Task FinishTakeoutSessionHandler_requires_takeout_context()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var finishHandler = new FinishTakeoutSessionHandler(mongo.Database);

        var ex = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IBool>(finishHandler, SelfId, new RequestFinishTakeoutSession { Success = true }));
        ex.RpcError.ErrorCode.ShouldBe(403);
        ex.RpcError.Message.ShouldBe("TAKEOUT_REQUIRED");
    }

    // ─────────────────────────── Split Ranges & InvokeWithMessagesRange ───────────────────────────

    [RequiresMongoDbFact]
    public async Task GetSplitRangesHandler_returns_single_range_for_small_mailbox_and_disjoint_splits_for_large_mailbox()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var opts = new Mock<IOptionsMonitor<TakeoutOptions>>();
        opts.SetupGet(o => o.CurrentValue).Returns(new TakeoutOptions { SplitRangeSize = 100 });

        var handler = new GetSplitRangesHandler(mongo.Database, opts.Object);

        // Empty mailbox -> [1, int.MaxValue]
        var emptyRanges = await InvokeAsync<TVector<IMessageRange>>(handler, SelfId, new RequestGetSplitRanges());
        emptyRanges.Count.ShouldBe(1);
        var r0 = emptyRanges[0].ShouldBeOfType<TMessageRange>();
        r0.MinId.ShouldBe(1);
        r0.MaxId.ShouldBe(int.MaxValue);

        // Insert messages spanning 5..260 (> SplitRangeSize=100)
        var msgs = mongo.Database.GetCollection<BsonDocument>("eventflow-messagereadmodel");
        await msgs.InsertManyAsync([
            new BsonDocument { ["_id"] = "m1", ["OwnerPeerId"] = SelfId, ["MessageId"] = 5, ["IsQuickReplyMessage"] = false },
            new BsonDocument { ["_id"] = "m2", ["OwnerPeerId"] = SelfId, ["MessageId"] = 150, ["IsQuickReplyMessage"] = false },
            new BsonDocument { ["_id"] = "m3", ["OwnerPeerId"] = SelfId, ["MessageId"] = 260, ["IsQuickReplyMessage"] = false }
        ]);

        var ranges = await InvokeAsync<TVector<IMessageRange>>(handler, SelfId, new RequestGetSplitRanges());
        ranges.Count.ShouldBe(3);
        var typed = ranges.Cast<TMessageRange>().ToList();
        typed[0].MinId.ShouldBe(1);
        typed[0].MaxId.ShouldBe(100);
        typed[1].MinId.ShouldBe(101);
        typed[1].MaxId.ShouldBe(200);
        typed[2].MinId.ShouldBe(201);
        typed[2].MaxId.ShouldBe(int.MaxValue);
    }

    [Fact]
    public async Task InvokeWithMessagesRangeHandler_sets_context_and_validates_bounds()
    {
        MessageRangeScope? observed = null;
        var innerHandler = new Mock<IObjectHandler>();
        innerHandler.Setup(h => h.HandleAsync(It.IsAny<IRequestInput>(), It.IsAny<IObject>()))
            .Callback(() => observed = MessageRangeContext.CurrentRange)
            .ReturnsAsync(new TBoolTrue());

        var innerQuery = new RequestGetSplitRanges();
        var helper = new Mock<IHandlerHelper>();
        var handlerOut = innerHandler.Object;
        helper.Setup(h => h.TryGetHandler(innerQuery.ConstructorId, out handlerOut)).Returns(true);

        var wrapper = new InvokeWithMessagesRangeHandler(helper.Object);

        await InvokeAsync<IObject>(wrapper, SelfId, new RequestInvokeWithMessagesRange
        {
            Range = new TMessageRange { MinId = 10, MaxId = 50 },
            Query = innerQuery
        });

        observed.ShouldNotBeNull();
        observed!.MinId.ShouldBe(10);
        observed.MaxId.ShouldBe(50);
        MessageRangeContext.CurrentRange.ShouldBeNull();

        var badEx = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IObject>(wrapper, SelfId, new RequestInvokeWithMessagesRange
            {
                Range = new TMessageRange { MinId = 50, MaxId = 10 },
                Query = innerQuery
            }));
        badEx.RpcError.Message.ShouldBe("INPUT_CONSTRUCTOR_INVALID");
    }

    // ─────────────────────────── Left Channels ───────────────────────────

    [Fact]
    public async Task GetLeftChannelsHandler_enforces_takeout_flags_filters_by_type_and_paginates_by_offset()
    {
        var qp = new Mock<IQueryProcessor>();
        var leftIds = Enumerable.Range(1, 120).Select(i => 1_000_000_500L + i).ToList();
        // Add 1 broadcast channel at the end
        leftIds.Add(ChannelId);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetLeftChannelIdsQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(leftIds);

        var channelModels = leftIds.Select(id =>
        {
            var m = new Mock<IChannelReadModel>();
            m.SetupGet(c => c.ChannelId).Returns(id);
            m.SetupGet(c => c.IsDeleted).Returns(false);
            m.SetupGet(c => c.MegaGroup).Returns(id != ChannelId);
            m.SetupGet(c => c.Broadcast).Returns(id == ChannelId);
            return m.Object;
        }).ToList();

        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(c => c.GetListAsync(It.IsAny<IEnumerable<long>>())).ReturnsAsync(channelModels);

        var chatConverter = new Mock<IChatConverterService>();
        chatConverter.Setup(c => c.GetChannelListAsync(
                It.IsAny<IRequestWithAccessHashKeyId>(),
                It.IsAny<List<long>>(),
                It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>?>()))
            .ReturnsAsync((IRequestWithAccessHashKeyId _, List<long> ids, IReadOnlyCollection<IChannelMemberReadModel>? _) =>
                ids.Select(id => (IChat)new TChannel { Id = id, Title = $"Ch {id}", Photo = new TChatPhotoEmpty() }).ToList());

        var handler = new GetLeftChannelsHandler(qp.Object, channelApp.Object, chatConverter.Object);

        // No takeout -> 403 TAKEOUT_REQUIRED
        var noTakeoutEx = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IChats>(handler, SelfId, new RequestGetLeftChannels { Offset = 0 }));
        noTakeoutEx.RpcError.ErrorCode.ShouldBe(403);
        noTakeoutEx.RpcError.Message.ShouldBe("TAKEOUT_REQUIRED");

        // Contacts-only takeout -> 403 TAKEOUT_REQUIRED
        using (TakeoutContext.Enter(new TakeoutSessionScope(1, Contacts: true)))
        {
            var wrongFlagsEx = await Should.ThrowAsync<RpcException>(() =>
                InvokeAsync<IChats>(handler, SelfId, new RequestGetLeftChannels { Offset = 0 }));
            wrongFlagsEx.RpcError.Message.ShouldBe("TAKEOUT_REQUIRED");
        }

        // MessageChannels only -> returns only broadcast channel (1 total)
        using (TakeoutContext.Enter(new TakeoutSessionScope(1, MessageChannels: true)))
        {
            var res = (await InvokeAsync<IChats>(handler, SelfId, new RequestGetLeftChannels { Offset = 0 }))
                .ShouldBeOfType<TChats>();
            res.Chats.Count.ShouldBe(1);
            res.Chats[0].Id.ShouldBe(ChannelId);
            res.Chats[0].ShouldBeOfType<TChannel>().Left.ShouldBeTrue();
        }

        // MessageMegagroups + MessageChannels -> 121 total: page 1 (100, TChatsSlice) + page 2 (21, TChats)
        using (TakeoutContext.Enter(new TakeoutSessionScope(1, MessageMegagroups: true, MessageChannels: true)))
        {
            var page1 = (await InvokeAsync<IChats>(handler, SelfId, new RequestGetLeftChannels { Offset = 0 }))
                .ShouldBeOfType<TChatsSlice>();
            page1.Count.ShouldBe(121);
            page1.Chats.Count.ShouldBe(100);

            var page2 = (await InvokeAsync<IChats>(handler, SelfId, new RequestGetLeftChannels { Offset = 100 }))
                .ShouldBeOfType<TChats>();
            page2.Chats.Count.ShouldBe(21);

            page1.Chats.Select(c => c.Id).Intersect(page2.Chats.Select(c => c.Id)).ShouldBeEmpty();
        }
    }

    // ─────────────────────────── Upload.GetFile & Other Data ───────────────────────────

    [RequiresMongoDbFact]
    public async Task GetFileHandler_InputTakeoutFileLocation_requires_takeout_returns_TakeoutFileEmpty_and_streams_json_chunks()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetDeviceByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetDialogFiltersQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetGlobalPrivacySettingsQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GlobalPrivacySettings?)null);

        var userApp = new Mock<IUserAppService>();
        userApp.Setup(u => u.GetAsync((long?)SelfId)).ReturnsAsync((IUserReadModel?)null);

        var blockCache = new Mock<IBlockCacheAppService>();
        blockCache.Setup(b => b.GetBlockedAsync(SelfId, 0, 1000, false))
            .ReturnsAsync(new BlockedPeerCachePage(0, []));

        var otherDataService = new TakeoutOtherDataService(mongo.Database, qp.Object, userApp.Object, blockCache.Object);
        var handler = new GetFileHandler(
            mongo.Database,
            NullLogger<GetFileHandler>.Instance,
            Mock.Of<IHlsGroupCallStreamService>(),
            Mock.Of<IEncryptedFileStore>(),
            Mock.Of<IPassportFileStore>(),
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFileReferenceHelper>(),
            otherDataService,
            Mock.Of<ITakeoutFileForwarder>());

        // Outside takeout -> 403 TAKEOUT_REQUIRED
        var noTakeoutEx = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IFile>(handler, SelfId, new RequestGetFile
            {
                Location = new TInputTakeoutFileLocation(),
                Offset = 0,
                Limit = 1024
            }));
        noTakeoutEx.RpcError.ErrorCode.ShouldBe(403);
        noTakeoutEx.RpcError.Message.ShouldBe("TAKEOUT_REQUIRED");

        // Inside takeout with no extra data -> 400 TAKEOUT_FILE_EMPTY
        using (TakeoutContext.Enter(new TakeoutSessionScope(10)))
        {
            var emptyEx = await Should.ThrowAsync<RpcException>(() =>
                InvokeAsync<IFile>(handler, SelfId, new RequestGetFile
                {
                    Location = new TInputTakeoutFileLocation(),
                    Offset = 0,
                    Limit = 1024
                }));
            emptyEx.RpcError.ErrorCode.ShouldBe(400);
            emptyEx.RpcError.Message.ShouldBe("TAKEOUT_FILE_EMPTY");
        }

        // Now populate device IP & blocked peer -> valid UTF-8 JSON downloaded in small chunks + EOF empty chunk
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetDeviceByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MockDevice(42L, 1_700_000_000, isActive: true, ip: "198.51.100.10")]);
        blockCache.Setup(b => b.GetBlockedAsync(SelfId, 0, 1000, false))
            .ReturnsAsync(new BlockedPeerCachePage(1, [new BlockedPeerCacheItem(PeerType.User, UserBId, 1_700_000_123)]));

        using (TakeoutContext.Enter(new TakeoutSessionScope(11)))
        {
            var assembled = new List<byte>();
            long offset = 0;
            const int chunkLimit = 32;
            while (true)
            {
                var part = (await InvokeAsync<IFile>(handler, SelfId, new RequestGetFile
                {
                    Location = new TInputTakeoutFileLocation(),
                    Offset = offset,
                    Limit = chunkLimit
                })).ShouldBeOfType<TFile>();

                if (part.Bytes.Length == 0)
                {
                    break;
                }

                assembled.AddRange(part.Bytes.ToArray());
                offset += chunkLimit;
            }

            var json = Encoding.UTF8.GetString(assembled.ToArray());
            using var doc = JsonDocument.Parse(json);
            doc.RootElement.GetProperty("ips")[0].GetProperty("ip").GetString().ShouldBe("198.51.100.10");
            doc.RootElement.GetProperty("blocked_peers")[0].GetProperty("peer_id").GetInt64().ShouldBe(UserBId);
        }
    }

    [RequiresMongoDbFact]
    public async Task GetFileHandler_forwards_stored_files_inside_takeout_and_checks_file_reference()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var forwarder = new Mock<ITakeoutFileForwarder>();
        var fileRefHelper = new StubFileReferenceHelper();
        var handler = new GetFileHandler(
            mongo.Database,
            NullLogger<GetFileHandler>.Instance,
            Mock.Of<IHlsGroupCallStreamService>(),
            Mock.Of<IEncryptedFileStore>(),
            Mock.Of<IPassportFileStore>(),
            Mock.Of<IAccessHashHelper2>(),
            fileRefHelper,
            Mock.Of<ITakeoutOtherDataService>(),
            forwarder.Object);

        var req = new RequestGetFile
        {
            Location = new TInputDocumentFileLocation
            {
                Id = 555_001,
                AccessHash = 123,
                FileReference = new byte[] { 1, 2, 3 },
                ThumbSize = string.Empty
            },
            Offset = 0,
            Limit = 65536
        };

        using (TakeoutContext.Enter(new TakeoutSessionScope(77, Files: true, FileMaxSize: 10_000_000)))
        {
            var res = await InvokeAsync<IFile>(handler, SelfId, req);
            res.ShouldBeNull();
            forwarder.Verify(f => f.ForwardAsync(It.IsAny<IRequestInput>(), req), Times.Once);
        }

        // Expired file_reference must still fail BEFORE forwarding
        fileRefHelper.ThrowOnCheck = new RpcException(RpcErrors.RpcErrors400.FileReferenceExpired);

        using (TakeoutContext.Enter(new TakeoutSessionScope(77, Files: true)))
        {
            var refEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync<IFile>(handler, SelfId, req));
            refEx.RpcError.Message.ShouldBe("FILE_REFERENCE_EXPIRED");
        }
    }

    // ─────────────────────────── OffsetHelper & Forward Pagination ───────────────────────────

    [Fact]
    public void OffsetHelper_classifies_forward_export_first_message_and_positive_add_offset_correctly()
    {
        var helper = new OffsetHelper();

        // tdesktop checkFirstMessageDate: offset_id=1, add_offset=-1, limit=1 -> Forward newer slice (>= 1, skip=0, take=1)
        var firstMsg = helper.GetOffsetInfo(addOffset: -1, offsetId: 1, limit: 1, minId: 0, maxId: 0, minDate: 0, maxDate: 0);
        firstMsg.LoadType.ShouldBe(LoadType.Forward);
        firstMsg.NewerSkip.ShouldBe(0);
        firstMsg.NewerTake.ShouldBe(1);
        firstMsg.OlderTake.ShouldBe(0);

        // tdesktop forward slice: offset_id=101, add_offset=-100, limit=100 -> Forward newer slice (>= 101, skip=0, take=100)
        var slice = helper.GetOffsetInfo(addOffset: -100, offsetId: 101, limit: 100, minId: 0, maxId: 0, minDate: 0, maxDate: 0);
        slice.LoadType.ShouldBe(LoadType.Forward);
        slice.NewerSkip.ShouldBe(0);
        slice.NewerTake.ShouldBe(100);
        slice.OlderTake.ShouldBe(0);

        // add_offset == -limit - 1 -> Forward skipping 1 newer item (excludes offset_id when present)
        var strictForward = helper.GetOffsetInfo(addOffset: -101, offsetId: 100, limit: 100, minId: 0, maxId: 0, minDate: 0, maxDate: 0);
        strictForward.LoadType.ShouldBe(LoadType.Forward);
        strictForward.NewerSkip.ShouldBe(1);
        strictForward.NewerTake.ShouldBe(100);
        strictForward.OlderTake.ShouldBe(0);

        // add_offset == -1 with limit > 1 -> AroundMessage (1 newer >= offset_id + 19 older < offset_id)
        var backwardInclusive = helper.GetOffsetInfo(addOffset: -1, offsetId: 50, limit: 20, minId: 0, maxId: 0, minDate: 0, maxDate: 0);
        backwardInclusive.LoadType.ShouldBe(LoadType.AroundMessage);
        backwardInclusive.NewerSkip.ShouldBe(0);
        backwardInclusive.NewerTake.ShouldBe(1);
        backwardInclusive.OlderSkip.ShouldBe(0);
        backwardInclusive.OlderTake.ShouldBe(19);

        // Positive add_offset -> Backward with OlderSkip
        var positiveSkip = helper.GetOffsetInfo(addOffset: 10, offsetId: 50, limit: 20, minId: 0, maxId: 0, minDate: 0, maxDate: 0);
        positiveSkip.LoadType.ShouldBe(LoadType.Backward);
        positiveSkip.OlderSkip.ShouldBe(10);
        positiveSkip.OlderTake.ShouldBe(20);
        positiveSkip.OffsetId.ShouldBe(50);
    }

    // ─────────────────────────── GetHistory / GetMessages / Search / GetReplies ───────────────────────────

    [Fact]
    public async Task GetHistoryHandler_passes_offset_date_and_applies_MessageRange_only_to_non_channel_peers()
    {
        GetHistoryInput? capturedPrivate = null;
        GetHistoryInput? capturedChannel = null;

        var msgService = new Mock<IMessageAppService>();
        msgService.Setup(m => m.GetHistoryAsync(It.IsAny<GetHistoryInput>()))
            .Callback<GetHistoryInput>(i =>
            {
                if (i.Peer.PeerType == PeerType.Channel) capturedChannel = i;
                else capturedPrivate = i;
            })
            .ReturnsAsync(new GetMessageOutput());

        var qp = new Mock<IQueryProcessor>();
        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.GetPeer(It.IsAny<IInputPeer>(), SelfId))
            .Returns((IInputPeer ip, long _) => ip switch
            {
                TInputPeerChannel ch => new Peer(PeerType.Channel, ch.ChannelId),
                _ => new Peer(PeerType.User, UserBId)
            });

        var chModel = new Mock<IChannelReadModel>();
        chModel.SetupGet(c => c.ChannelId).Returns(ChannelId);
        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(c => c.GetAsync((long?)ChannelId)).ReturnsAsync(chModel.Object);
        channelApp.Setup(c => c.SendRpcErrorIfNoReadAccessAsync(It.IsAny<IRequestInput>(), chModel.Object)).ReturnsAsync(false);

        var converter = new Mock<IGetHistoryConverterService>();
        converter.Setup(c => c.ToMessages(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<GetMessageOutput>()))
            .Returns(new TMessages { Chats = [], Messages = [], Users = [], Topics = [] });

        var handler = new GetHistoryHandler(
            msgService.Object,
            qp.Object,
            peerHelper.Object,
            channelApp.Object,
            converter.Object,
            Mock.Of<IAccessHashHelper2>());

        using (MessageRangeContext.Enter(new MessageRangeScope(100, 200)))
        {
            await InvokeAsync<IMessages>(handler, SelfId, new RequestGetHistory
            {
                Peer = new TInputPeerUser { UserId = UserBId, AccessHash = 1 },
                OffsetDate = 1_700_000_500,
                Limit = 10
            });

            await InvokeAsync<IMessages>(handler, SelfId, new RequestGetHistory
            {
                Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 1 },
                OffsetDate = 1_700_000_600,
                Limit = 10
            });
        }

        capturedPrivate.ShouldNotBeNull();
        capturedPrivate!.OffsetDate.ShouldBe(1_700_000_500);
        capturedPrivate.RangeMinId.ShouldBe(100);
        capturedPrivate.RangeMaxId.ShouldBe(200);

        capturedChannel.ShouldNotBeNull();
        capturedChannel!.OffsetDate.ShouldBe(1_700_000_600);
        // Channel history must NOT be clipped by personal mailbox split ranges
        capturedChannel.RangeMinId.ShouldBe(0);
        capturedChannel.RangeMaxId.ShouldBe(0);
    }

    [Fact]
    public async Task GetMessagesHandler_filters_requested_ids_by_MessageRange()
    {
        GetMessagesInput? captured = null;
        var msgService = new Mock<IMessageAppService>();
        msgService.Setup(m => m.GetMessagesAsync(It.IsAny<GetMessagesInput>()))
            .Callback<GetMessagesInput>(i => captured = i)
            .ReturnsAsync(new GetMessageOutput());

        var converter = new Mock<IGetHistoryConverterService>();
        converter.Setup(c => c.ToMessages(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<GetMessageOutput>()))
            .Returns(new TMessages { Chats = [], Messages = [], Users = [], Topics = [] });

        var handler = new MyTelegram.Messenger.Handlers.LatestLayer.Messages.GetMessagesHandler(msgService.Object, converter.Object);

        using (MessageRangeContext.Enter(new MessageRangeScope(10, 20)))
        {
            await InvokeAsync<IMessages>(handler, SelfId, new MyTelegram.Schema.Messages.RequestGetMessages
            {
                Id = [new TInputMessageID { Id = 5 }, new TInputMessageID { Id = 15 }, new TInputMessageID { Id = 25 }]
            });
        }

        captured.ShouldNotBeNull();
        captured!.MessageIdList.ShouldBe([15]);
    }

    [RequiresMongoDbFact]
    public async Task SearchHandler_allows_empty_query_with_from_self_and_left_channel_takeout_self_search()
    {
        using var mongo = EmbeddedMongoServer.Start();
        SearchInput? captured = null;

        var msgService = new Mock<IMessageAppService>();
        msgService.Setup(m => m.SearchAsync(It.IsAny<SearchInput>()))
            .Callback<SearchInput>(i => captured = i)
            .ReturnsAsync(new GetMessageOutput());

        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.GetPeer(It.IsAny<IInputPeer>(), SelfId))
            .Returns((IInputPeer ip, long uid) => ip switch
            {
                TInputPeerSelf => new Peer(PeerType.Self, uid),
                TInputPeerChannel ch => new Peer(PeerType.Channel, ch.ChannelId),
                _ => new Peer(PeerType.User, UserBId)
            });

        var chModel = new Mock<IChannelReadModel>();
        chModel.SetupGet(c => c.ChannelId).Returns(MegagroupId);
        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(c => c.GetAsync((long?)MegagroupId)).ReturnsAsync(chModel.Object);
        channelApp.Setup(c => c.SendRpcErrorIfNotChannelMemberAsync(It.IsAny<IRequestInput>(), chModel.Object))
            .ThrowsAsync(new RpcException(RpcErrors.RpcErrors400.ChannelPrivate));

        var leftMember = new Mock<IChannelMemberReadModel>();
        leftMember.SetupGet(m => m.Left).Returns(true);
        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetChannelMemberByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(leftMember.Object);

        var converter = new Mock<IGetHistoryConverterService>();
        converter.Setup(c => c.ToMessages(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<GetMessageOutput>()))
            .Returns(new TMessages { Chats = [], Messages = [], Users = [], Topics = [] });

        var tokenizer = new Mock<ITokenizer>();
        tokenizer.Setup(t => t.BuildSearchTokens(It.IsAny<string>())).Returns([]);

        var handler = new MyTelegram.Messenger.Handlers.LatestLayer.Messages.SearchHandler(
            msgService.Object,
            tokenizer.Object,
            peerHelper.Object,
            Mock.Of<IAccessHashHelper2>(),
            channelApp.Object,
            converter.Object,
            qp.Object,
            mongo.Database,
            Mock.Of<IMessageEncryptionHelper>());

        // Outside takeout -> left private channel rejects with CHANNEL_PRIVATE
        var outsideEx = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IMessages>(handler, SelfId, new MyTelegram.Schema.Messages.RequestSearch
            {
                Peer = new TInputPeerChannel { ChannelId = MegagroupId, AccessHash = 1 },
                Q = string.Empty,
                FromId = new TInputPeerSelf(),
                Filter = new TInputMessagesFilterEmpty(),
                Limit = 100
            }));
        outsideEx.RpcError.Message.ShouldBe("CHANNEL_PRIVATE");

        // Inside takeout -> empty q + from_id=inputPeerSelf works and sets FilterSenderUserId=SelfId
        using (TakeoutContext.Enter(new TakeoutSessionScope(99, MessageMegagroups: true)))
        {
            await InvokeAsync<IMessages>(handler, SelfId, new MyTelegram.Schema.Messages.RequestSearch
            {
                Peer = new TInputPeerChannel { ChannelId = MegagroupId, AccessHash = 1 },
                Q = string.Empty,
                FromId = new TInputPeerSelf(),
                Filter = new TInputMessagesFilterEmpty(),
                Limit = 100
            });
        }

        captured.ShouldNotBeNull();
        captured!.FilterSenderUserId.ShouldBe(SelfId);
    }

    [Fact]
    public async Task GetRepliesHandler_uses_unsigned_VectorHashHelper_and_returns_NotModified()
    {
        var m1 = new Mock<IMessageReadModel>();
        m1.SetupGet(m => m.MessageId).Returns(10);
        var m2 = new Mock<IMessageReadModel>();
        m2.SetupGet(m => m.MessageId).Returns(20);

        var output = new GetMessageOutput([], [], [], [], [], [m2.Object, m1.Object], [], [], [], null, null, [],
            hasMoreData: false, isSearchGlobal: false, pts: 1, selfUserId: SelfId, limit: 20, offsetInfo: null)
        {
            TotalCount = 2
        };

        var msgService = new Mock<IMessageAppService>();
        msgService.Setup(m => m.GetRepliesAsync(It.IsAny<GetRepliesInput>())).ReturnsAsync(output);

        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.GetPeer(It.IsAny<IInputPeer>(), SelfId)).Returns(new Peer(PeerType.User, UserBId));

        var handler = new GetRepliesHandler(
            peerHelper.Object,
            msgService.Object,
            Mock.Of<IQueryProcessor>(),
            Mock.Of<IChannelAppService>(),
            Mock.Of<IGetHistoryConverterService>(), Mock.Of<IAccessHashHelper2>(), Mock.Of<IFromMessagePeerResolver>(), Mock.Of<MyTelegram.Messenger.Services.Bots.IBotForumDirectory>());

        var expectedHash = VectorHashHelper.ComputeHash([20L, 10L]);
        var res = await InvokeAsync<IMessages>(handler, SelfId, new RequestGetReplies
        {
            Peer = new TInputPeerUser { UserId = UserBId, AccessHash = 1 },
            MsgId = 5,
            Limit = 20,
            Hash = expectedHash
        });

        var notMod = res.ShouldBeOfType<TMessagesNotModified>();
        notMod.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ChannelsGetMessagesHandler_resolves_InputChannelFromMessage()
    {
        var fromMsgResolver = new Mock<IFromMessagePeerResolver>();
        fromMsgResolver.Setup(r => r.ResolveChannelIdAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputPeer>(), 77, ChannelId))
            .ReturnsAsync(ChannelId);

        var chModel = new Mock<IChannelReadModel>();
        chModel.SetupGet(c => c.ChannelId).Returns(ChannelId);
        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(c => c.GetAsync(It.Is<long?>(id => id == ChannelId))).ReturnsAsync(chModel.Object);
        channelApp.Setup(c => c.GetAsync(ChannelId)).ReturnsAsync(chModel.Object);
        channelApp.Setup(c => c.SendRpcErrorIfNoReadAccessAsync(It.IsAny<IRequestInput>(), chModel.Object)).ReturnsAsync(false);

        var msgService = new Mock<IMessageAppService>();
        msgService.Setup(m => m.GetMessagesAsync(It.IsAny<GetMessagesInput>())).ReturnsAsync(new GetMessageOutput());

        var converter = new Mock<IGetHistoryConverterService>();
        converter.Setup(c => c.ToMessagesResponseAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<GetMessageOutput>()))
            .ReturnsAsync(new TChannelMessages { Chats = [], Messages = [], Users = [], Topics = [] });

        var handler = new MyTelegram.Messenger.Handlers.LatestLayer.Channels.GetMessagesHandler(
            msgService.Object,
            channelApp.Object,
            converter.Object,
            fromMsgResolver.Object);

        var res = await InvokeAsync<IMessages>(handler, SelfId, new MyTelegram.Schema.Channels.RequestGetMessages
        {
            Channel = new TInputChannelFromMessage
            {
                Peer = new TInputPeerUser { UserId = UserBId, AccessHash = 1 },
                MsgId = 77,
                ChannelId = ChannelId
            },
            Id = [new TInputMessageID { Id = 12 }]
        });

        res.ShouldBeOfType<TChannelMessages>();
        fromMsgResolver.Verify(r => r.ResolveChannelIdAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputPeer>(), 77, ChannelId), Times.Once);
    }

    [Fact]
    public async Task GetDialogsHandler_sets_takeout_all_folders_skips_archive_folder_and_forwards_offsets_and_range()
    {
        GetDialogInput? captured = null;
        var dialogApp = new Mock<IDialogAppService>();
        dialogApp.Setup(d => d.GetDialogsAsync(It.IsAny<GetDialogInput>()))
            .Callback<GetDialogInput>(i => captured = i)
            .ReturnsAsync(new GetDialogOutput(SelfId, [], [], [], [], [], [], [], [], [], null, null, [], 1) { TotalCount = 5 });

        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.GetPeer(It.IsAny<IInputPeer>(), SelfId)).Returns(new Peer(PeerType.Empty, 0));

        var archive = new Mock<IArchiveFolderService>();
        archive.Setup(a => a.GetPinnedArchiveDialogAsync(SelfId))
            .ReturnsAsync(new TDialogFolder { Folder = new TFolder { Id = 1, Title = "Archive" }, Peer = new TPeerUser { UserId = UserBId } });

        var converter = new Mock<IDialogConverterService>();
        converter.Setup(c => c.ToDialogs(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<GetDialogOutput>()))
            .Returns(new TDialogsSlice { Count = 5, Chats = [], Dialogs = [], Messages = [], Users = [] });

        var handler = new GetDialogsHandler(dialogApp.Object, peerHelper.Object, archive.Object, converter.Object,
            Mock.Of<IChatConverterService>());

        using (TakeoutContext.Enter(new TakeoutSessionScope(1, MessageUsers: true)))
        using (MessageRangeContext.Enter(new MessageRangeScope(10, 50)))
        {
            var res = (await InvokeAsync<IDialogs>(handler, SelfId, new RequestGetDialogs
            {
                OffsetDate = 1_700_000_000,
                OffsetId = 42,
                OffsetPeer = new TInputPeerEmpty(),
                Limit = 1
            })).ShouldBeOfType<TDialogsSlice>();

            // Inside takeout, archive TDialogFolder must NOT be inserted
            res.Count.ShouldBe(5);
            res.Dialogs.ShouldBeEmpty();
        }

        captured.ShouldNotBeNull();
        captured!.IncludeAllFolders.ShouldBeTrue();
        captured.FilterByTakeoutFlags.ShouldBeTrue();
        captured.AllowUsers.ShouldBeTrue();
        captured.AllowChannels.ShouldBeFalse();
        captured.RangeMinId.ShouldBe(10);
        captured.RangeMaxId.ShouldBe(50);
        captured.OffsetDate.ShouldBe(1_700_000_000);
        captured.OffsetId.ShouldBe(42);
    }

    [Fact]
    public void BotMethodPolicy_forbids_all_user_only_takeout_methods_for_bots()
    {
        BotMethodPolicy.IsForbiddenForBot(BotId, new RequestInitTakeoutSession()).ShouldBeTrue();
        BotMethodPolicy.IsForbiddenForBot(BotId, new RequestFinishTakeoutSession()).ShouldBeTrue();
        BotMethodPolicy.IsForbiddenForBot(BotId, new RequestGetSplitRanges()).ShouldBeTrue();
        BotMethodPolicy.IsForbiddenForBot(BotId, new RequestGetLeftChannels()).ShouldBeTrue();
        BotMethodPolicy.IsForbiddenForBot(BotId, new RequestGetSaved()).ShouldBeTrue();

        // Wrapped inside invokeWithTakeout must also be rejected for bots
        BotMethodPolicy.IsForbiddenForBot(BotId, new RequestInvokeWithTakeout
        {
            TakeoutId = 1,
            Query = new RequestGetLeftChannels()
        }).ShouldBeTrue();

        // Regular user is allowed
        BotMethodPolicy.IsForbiddenForBot(SelfId, new RequestInitTakeoutSession()).ShouldBeFalse();
    }

    // ─────────────────────────── Query Handlers & DialogAppService & Stories ───────────────────────────

    [Fact]
    public async Task GetMessagesQueryHandler_and_Count_support_forward_export_first_message_offset_date_range_and_sender_channel()
    {
        var messages = new List<MongoMessageReadModel>
        {
            MakeMessage(1, date: 1000, ownerId: SelfId, peerType: PeerType.User, peerId: UserBId, senderUserId: SelfId),
            MakeMessage(2, date: 2000, ownerId: SelfId, peerType: PeerType.User, peerId: UserBId, senderUserId: UserBId),
            MakeMessage(3, date: 3000, ownerId: SelfId, peerType: PeerType.User, peerId: UserBId, senderUserId: SelfId),
            MakeMessage(4, date: 4000, ownerId: SelfId, peerType: PeerType.User, peerId: UserBId, senderUserId: UserBId),
            MakeMessage(5, date: 5000, ownerId: SelfId, peerType: PeerType.User, peerId: UserBId, senderUserId: SelfId),
            // Channel message sent as a channel
            MakeMessage(10, date: 6000, ownerId: ChannelId, peerType: PeerType.Channel, peerId: ChannelId,
                senderUserId: SelfId, senderPeerId: ChannelId)
        };

        var store = new FakeQueryOnlyStore<MongoMessageReadModel>(messages);
        var tokenStore = new FakeQueryOnlyStore<MongoMessageTokenReadModel>([]);
        var queryHandler = new GetMessagesQueryHandler(store, tokenStore, Mock.Of<IMongoDatabase>(), Mock.Of<IMessageEncryptionHelper>());
        var countHandler = new GetMessagesCountQueryHandler(store, tokenStore, Mock.Of<IMongoDatabase>(), Mock.Of<IMessageEncryptionHelper>());
        var offsetHelper = new OffsetHelper();
        var peer = new Peer(PeerType.User, UserBId);

        // 1. tdesktop checkFirstMessageDate: offset_id=1, add_offset=-1, limit=1 -> MUST return msg 1 (not skip it!)
        var firstOffset = offsetHelper.GetOffsetInfo(addOffset: -1, offsetId: 1, limit: 1, minId: 0, maxId: 0, minDate: 0, maxDate: 0);
        var firstRes = await queryHandler.ExecuteQueryAsync(
            new GetMessagesQuery(SelfId, MessageType.Unknown, null, [], 0, 1, firstOffset, peer, SelfId, 0), default);
        firstRes.Select(m => m.MessageId).ShouldBe([1]);

        // 2. tdesktop forward export: offset_id=1, add_offset=-2, limit=2 -> returns [2, 1]; next page offset_id=3, add_offset=-2, limit=2 -> [4, 3]; next -> [5]
        var page1Offset = offsetHelper.GetOffsetInfo(addOffset: -2, offsetId: 1, limit: 2, minId: 0, maxId: 0, minDate: 0, maxDate: 0);
        var page1 = await queryHandler.ExecuteQueryAsync(
            new GetMessagesQuery(SelfId, MessageType.Unknown, null, [], 0, 2, page1Offset, peer, SelfId, 0), default);
        page1.Select(m => m.MessageId).ShouldBe([2, 1]);

        var page2Offset = offsetHelper.GetOffsetInfo(addOffset: -2, offsetId: 3, limit: 2, minId: 0, maxId: 0, minDate: 0, maxDate: 0);
        var page2 = await queryHandler.ExecuteQueryAsync(
            new GetMessagesQuery(SelfId, MessageType.Unknown, null, [], 0, 2, page2Offset, peer, SelfId, 0), default);
        page2.Select(m => m.MessageId).ShouldBe([4, 3]);

        // 3. offset_date query + exact TotalCount & OffsetIdOffset (messages strictly newer than msg 2 -> msgs 3,4,5 => 3)
        var dateQuery = new GetMessagesQuery(SelfId, MessageType.Unknown, null, [], 0, 1,
            offsetHelper.GetOffsetInfo(0, 0, 1, 0, 0, 0, 0, offsetDate: 2999), peer, SelfId, 0, OffsetDate: 2999);
        var dateRes = await queryHandler.ExecuteQueryAsync(dateQuery, default);
        dateRes.Select(m => m.MessageId).ShouldBe([2]);
        var dateCount = await countHandler.ExecuteQueryAsync(new GetMessagesCountQuery(dateQuery), default);
        dateCount.ShouldBe(5);
        var dateOffsetIdOffset = await countHandler.ExecuteQueryAsync(new GetMessagesCountQuery(dateQuery, GreaterThanMessageId: 2), default);
        dateOffsetIdOffset.ShouldBe(3);

        // 4. RangeMinId/RangeMaxId clipping (inclusive [2, 4])
        var rangeQuery = new GetMessagesQuery(SelfId, MessageType.Unknown, null, [], 0, 10, null, peer, SelfId, 0,
            RangeMinId: 2, RangeMaxId: 4);
        var rangeRes = await queryHandler.ExecuteQueryAsync(rangeQuery, default);
        rangeRes.Select(m => m.MessageId).ShouldBe([4, 3, 2]);
        var rangeCount = await countHandler.ExecuteQueryAsync(new GetMessagesCountQuery(rangeQuery), default);
        rangeCount.ShouldBe(3);

        // 5. FilterSenderChannelId
        var chSenderQuery = new GetMessagesQuery(ChannelId, MessageType.Unknown, null, [], 0, 10, null,
            new Peer(PeerType.Channel, ChannelId), SelfId, 0, FilterSenderChannelId: ChannelId);
        var chSenderRes = await queryHandler.ExecuteQueryAsync(chSenderQuery, default);
        chSenderRes.Select(m => m.MessageId).ShouldBe([10]);
    }

    [Fact]
    public async Task GetLeftChannelIdsQueryHandler_paginates_by_skip_in_deterministic_ascending_order()
    {
        var members = new List<MongoChannelMemberReadModel>
        {
            MakeChannelMember(SelfId, 1_000_000_300, left: true),
            MakeChannelMember(SelfId, 1_000_000_100, left: true),
            MakeChannelMember(SelfId, 1_000_000_200, left: true),
            MakeChannelMember(SelfId, 1_000_000_400, left: false),
            MakeChannelMember(UserBId, 1_000_000_050, left: true)
        };

        var store = new FakeQueryOnlyStore<MongoChannelMemberReadModel>(members);
        var handler = new GetLeftChannelIdsQueryHandler(store);

        var page1 = await handler.ExecuteQueryAsync(new GetLeftChannelIdsQuery(SelfId, null, 0, 2), default);
        page1.ShouldBe([1_000_000_100, 1_000_000_200]);

        var page2 = await handler.ExecuteQueryAsync(new GetLeftChannelIdsQuery(SelfId, null, 2, 2), default);
        page2.ShouldBe([1_000_000_300]);
    }

    [Fact]
    public async Task GetDialogTopMessagesInRangeQueryHandler_returns_max_msg_per_peer_and_mailbox_max()
    {
        var messages = new List<MongoMessageReadModel>
        {
            MakeMessage(10, 1000, SelfId, PeerType.User, UserBId, SelfId),
            MakeMessage(25, 2000, SelfId, PeerType.User, UserBId, UserBId),
            MakeMessage(50, 3000, SelfId, PeerType.User, UserBId, SelfId),
            MakeMessage(15, 1500, SelfId, PeerType.User, SelfId, SelfId),
            MakeMessage(60, 4000, SelfId, PeerType.User, 2_000_099, SelfId)
        };

        var handler = new GetDialogTopMessagesInRangeQueryHandler(new FakeQueryOnlyStore<MongoMessageReadModel>(messages));
        var res = await handler.ExecuteQueryAsync(new GetDialogTopMessagesInRangeQuery(SelfId, 1, 30), default);

        res.MaxMailboxMessageId.ShouldBe(60);
        res.TopMessageByPeer[(PeerType.User, UserBId)].ShouldBe(25);
        res.TopMessageByPeer[(PeerType.User, SelfId)].ShouldBe(15);
        res.TopMessageByPeer.ContainsKey((PeerType.User, 2_000_099)).ShouldBeFalse();
    }

    [Fact]
    public async Task DialogAppService_paginates_by_real_top_message_date_and_applies_range_and_takeout_flags()
    {
        var userCId = 2_000_003L;
        var d1 = MakeDialog(SelfId, PeerType.User, UserBId, topMessage: 50, creationTime: 100);
        var d2 = MakeDialog(SelfId, PeerType.User, userCId, topMessage: 20, creationTime: 200);
        var d3 = MakeDialog(SelfId, PeerType.Channel, ChannelId, topMessage: 5, creationTime: 300);

        var m50 = MakeMessage(50, date: 5000, SelfId, PeerType.User, UserBId, SelfId);
        var m20 = MakeMessage(20, date: 2000, SelfId, PeerType.User, userCId, userCId);
        var mCh = MakeMessage(5, date: 3500, ChannelId, PeerType.Channel, ChannelId, SelfId);

        var chModel = new Mock<IChannelReadModel>();
        chModel.SetupGet(c => c.ChannelId).Returns(ChannelId);
        chModel.SetupGet(c => c.IsDeleted).Returns(false);
        chModel.SetupGet(c => c.Broadcast).Returns(true);
        chModel.SetupGet(c => c.MegaGroup).Returns(false);
        chModel.SetupGet(c => c.TopMessageId).Returns(5);

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetDialogsQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([d1, d2, d3]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetMessagesByIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([m50, m20, mCh]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetChannelMemberListByChannelIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetPollsQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetChosenVoteAnswersQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetPtsByPeerIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IPtsReadModel?)null);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetContactListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetPtsByPeerIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(c => c.GetListAsync(It.IsAny<IEnumerable<long>>())).ReturnsAsync([chModel.Object]);
        var userApp = new Mock<IUserAppService>();
        userApp.Setup(u => u.GetListAsync(It.IsAny<IEnumerable<long>>())).ReturnsAsync([]);
        var photoApp = new Mock<IPhotoAppService>();
        photoApp.Setup(p => p.GetListAsync(It.IsAny<IEnumerable<long>>())).ReturnsAsync([]);
        var privacyApp = new Mock<IPrivacyAppService>();
        privacyApp.Setup(p => p.GetPrivacyListAsync(It.IsAny<IReadOnlyList<long>>())).ReturnsAsync([]);

        var svc = new DialogAppService(
            Mock.Of<ICommandBus>(),
            qp.Object,
            photoApp.Object,
            privacyApp.Object,
            channelApp.Object,
            userApp.Object,
            new PeerHelper(),
            new OffsetHelper());

        // Page 1 (limit 2): sorted by top-msg date desc -> UserB(5000), Channel(3500); TotalCount = 3
        var page1 = await svc.GetDialogsAsync(new GetDialogInput
        {
            OwnerId = SelfId,
            Limit = 2,
            IncludeAllFolders = true
        });
        page1.TotalCount.ShouldBe(3);
        page1.DialogList.Select(d => d.ToPeerId).ShouldBe([UserBId, ChannelId]);

        // Page 2 with OffsetDate=3500, OffsetId=5, OffsetPeer=Channel -> returns only UserC(2000); TotalCount still 3
        var page2 = await svc.GetDialogsAsync(new GetDialogInput
        {
            OwnerId = SelfId,
            Limit = 2,
            OffsetDate = 3500,
            OffsetId = 5,
            OffsetPeer = new Peer(PeerType.Channel, ChannelId),
            IncludeAllFolders = true
        });
        page2.TotalCount.ShouldBe(3);
        page2.DialogList.Select(d => d.ToPeerId).ShouldBe([userCId]);

        // Takeout filter AllowUsers=true, AllowChannels=false -> excludes channel, TotalCount = 2
        var usersOnly = await svc.GetDialogsAsync(new GetDialogInput
        {
            OwnerId = SelfId,
            Limit = 10,
            IncludeAllFolders = true,
            FilterByTakeoutFlags = true,
            AllowUsers = true,
            AllowChannels = false
        });
        usersOnly.TotalCount.ShouldBe(2);
        usersOnly.DialogList.Select(d => d.ToPeerId).ShouldBe([UserBId, userCId]);

        // Left channel must be excluded from messages.getDialogs (no PeerIdList) but preserved for getPeerDialogs
        var leftMember = MakeChannelMember(SelfId, ChannelId, left: true);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetChannelMemberListByChannelIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([leftMember]);

        var withoutLeft = await svc.GetDialogsAsync(new GetDialogInput
        {
            OwnerId = SelfId,
            Limit = 10,
            IncludeAllFolders = true
        });
        withoutLeft.TotalCount.ShouldBe(2);
        withoutLeft.DialogList.Select(d => d.ToPeerId).ShouldBe([UserBId, userCId]);

        var explicitPeerDialog = await svc.GetDialogsAsync(new GetDialogInput
        {
            OwnerId = SelfId,
            Limit = 10,
            PeerIdList = [ChannelId]
        });
        explicitPeerDialog.DialogList.Any(d => d.ToPeerId == ChannelId).ShouldBeTrue();
    }

    [RequiresMongoDbFact]
    public async Task GetStoriesByIDHandler_hydrates_story_photos_and_documents()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var col = mongo.Database.GetCollection<StoryDocument>("stories");
        await col.InsertOneAsync(new StoryDocument
        {
            Id = ObjectId.GenerateNewId(),
            OwnerPeerId = SelfId,
            OwnerPeerType = (int)PeerType.User,
            StoryId = 1,
            Date = 1_700_000_000,
            ExpireDate = 1_700_086_400,
            MediaType = StoryHelper.MediaTypePhoto,
            MediaFileId = 777_001,
            Deleted = false
        });

        var access = new Mock<IStoryAccessService>();
        access.Setup(a => a.ResolveReadablePeerAsync(It.IsAny<IInputPeer>(), SelfId))
            .ReturnsAsync((SelfId, (int)PeerType.User));
        access.Setup(a => a.GetViewerContextAsync(SelfId, It.IsAny<IEnumerable<long>>()))
            .ReturnsAsync(StoryViewerContext.Empty(SelfId));
        access.Setup(a => a.FilterVisible(It.IsAny<IEnumerable<StoryDocument>>(), SelfId, It.IsAny<StoryViewerContext>()))
            .Returns((IEnumerable<StoryDocument> docs, long _, StoryViewerContext _) => docs.ToList());
        access.Setup(a => a.CanActAsPeerAsync(SelfId, (int)PeerType.User, SelfId, StoryRight.Edit))
            .ReturnsAsync(true);

        var photoMock = new Mock<IPhotoReadModel>();
        photoMock.SetupGet(p => p.PhotoId).Returns(777_001);
        photoMock.SetupGet(p => p.AccessHash).Returns(999);
        photoMock.SetupGet(p => p.Date).Returns(1_700_000_000);
        photoMock.SetupGet(p => p.DcId).Returns(2);
        photoMock.SetupGet(p => p.Sizes).Returns([new PhotoSize(100, 100, 1234, "m")]);

        var builder = new Mock<IStoryResponseBuilder>();
        builder.Setup(b => b.GetSentReactionsAsync(SelfId, (int)PeerType.User, It.IsAny<IEnumerable<int>>(), SelfId))
            .ReturnsAsync(new Dictionary<int, IReaction>());
        builder.Setup(b => b.GetStoryDocumentsAsync(It.IsAny<IEnumerable<StoryDocument>>()))
            .ReturnsAsync(new Dictionary<long, IDocumentReadModel>());
        builder.Setup(b => b.GetStoryPhotosAsync(It.IsAny<IEnumerable<StoryDocument>>()))
            .ReturnsAsync(new Dictionary<long, IPhotoReadModel> { [777_001] = photoMock.Object });
        builder.Setup(b => b.BuildPeersAsync(It.IsAny<IRequestInput>(), It.IsAny<IEnumerable<StoryDocument>>(), It.IsAny<IEnumerable<long>>()))
            .ReturnsAsync(new StoryPeerBundle { Users = [], Chats = [] });

        var fileRef = new StubFileReferenceHelper();

        var handler = new GetStoriesByIDHandler(mongo.Database, access.Object, builder.Object, fileRef);
        var res = (await InvokeAsync<IStories>(handler, SelfId, new RequestGetStoriesByID
        {
            Peer = new TInputPeerSelf(),
            Id = [1]
        })).ShouldBeOfType<TStories>();

        res.Stories.Count.ShouldBe(1);
        var item = res.Stories[0].ShouldBeOfType<TStoryItem>();
        var mediaPhoto = item.Media.ShouldBeOfType<TMessageMediaPhoto>();
        mediaPhoto.Photo.ShouldBeOfType<TPhoto>().Id.ShouldBe(777_001);
        builder.Verify(b => b.GetStoryPhotosAsync(It.IsAny<IEnumerable<StoryDocument>>()), Times.Once);
        builder.Verify(b => b.GetStoryDocumentsAsync(It.IsAny<IEnumerable<StoryDocument>>()), Times.Once);
    }

    [RequiresMongoDbFact]
    public async Task GetStoriesArchiveHandler_includes_active_stories_only_inside_takeout()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var col = mongo.Database.GetCollection<StoryDocument>("stories");
        await col.InsertManyAsync([
            new StoryDocument
            {
                Id = ObjectId.GenerateNewId(),
                OwnerPeerId = SelfId,
                OwnerPeerType = (int)PeerType.User,
                StoryId = 1,
                Date = now - 200_000,
                ExpireDate = now - 100_000,
                MediaType = StoryHelper.MediaTypePhoto,
                MediaFileId = 777_001,
                Deleted = false
            },
            new StoryDocument
            {
                Id = ObjectId.GenerateNewId(),
                OwnerPeerId = SelfId,
                OwnerPeerType = (int)PeerType.User,
                StoryId = 2,
                Date = now - 60,
                ExpireDate = now + 86_400,
                MediaType = StoryHelper.MediaTypePhoto,
                MediaFileId = 777_002,
                Deleted = false
            }
        ]);

        var access = new Mock<IStoryAccessService>();
        access.Setup(a => a.ResolveOwnedPeerAsync(It.IsAny<IInputPeer>(), SelfId, StoryRight.Edit))
            .ReturnsAsync((SelfId, (int)PeerType.User));

        var builder = new Mock<IStoryResponseBuilder>();
        builder.Setup(b => b.GetSentReactionsAsync(SelfId, (int)PeerType.User, It.IsAny<IEnumerable<int>>(), SelfId))
            .ReturnsAsync(new Dictionary<int, IReaction>());
        builder.Setup(b => b.GetStoryDocumentsAsync(It.IsAny<IEnumerable<StoryDocument>>()))
            .ReturnsAsync(new Dictionary<long, IDocumentReadModel>());
        builder.Setup(b => b.GetStoryPhotosAsync(It.IsAny<IEnumerable<StoryDocument>>()))
            .ReturnsAsync(new Dictionary<long, IPhotoReadModel>());
        builder.Setup(b => b.BuildPeersAsync(It.IsAny<IRequestInput>(), It.IsAny<IEnumerable<StoryDocument>>(), It.IsAny<IEnumerable<long>>()))
            .ReturnsAsync(new StoryPeerBundle { Users = [], Chats = [] });

        var handler = new GetStoriesArchiveHandler(mongo.Database, access.Object, builder.Object, new StubFileReferenceHelper());

        // Outside takeout: only expired story (StoryId=1)
        var regular = (await InvokeAsync<IStories>(handler, SelfId, new RequestGetStoriesArchive
        {
            Peer = new TInputPeerSelf(),
            OffsetId = 0,
            Limit = 10
        })).ShouldBeOfType<TStories>();
        regular.Count.ShouldBe(1);
        regular.Stories.Select(s => s.Id).ShouldBe([1]);

        // Inside takeout: both expired AND active stories (StoryId=2, 1)
        using (TakeoutContext.Enter(new TakeoutSessionScope(55)))
        {
            var takeout = (await InvokeAsync<IStories>(handler, SelfId, new RequestGetStoriesArchive
            {
                Peer = new TInputPeerSelf(),
                OffsetId = 0,
                Limit = 10
            })).ShouldBeOfType<TStories>();
            takeout.Count.ShouldBe(2);
            takeout.Stories.Select(s => s.Id).ShouldBe([2, 1]);
        }
    }

    // ─────────────────────────── Helpers ───────────────────────────

    private static MongoMessageReadModel MakeMessage(
        int messageId,
        int date,
        long ownerId,
        PeerType peerType,
        long peerId,
        long senderUserId,
        long senderPeerId = 0)
    {
        var m = new MongoMessageReadModel();
        SetProp(m, nameof(MessageReadModel.Id), $"{ownerId}_{messageId}");
        SetProp(m, nameof(MessageReadModel.MessageId), messageId);
        SetProp(m, nameof(MessageReadModel.Date), date);
        SetProp(m, nameof(MessageReadModel.OwnerPeerId), ownerId);
        SetProp(m, nameof(MessageReadModel.ToPeerType), peerType);
        SetProp(m, nameof(MessageReadModel.ToPeerId), peerId);
        SetProp(m, nameof(MessageReadModel.SenderUserId), senderUserId);
        SetProp(m, nameof(MessageReadModel.SenderPeerId), senderPeerId > 0 ? senderPeerId : senderUserId);
        SetProp(m, nameof(MessageReadModel.Message), $"msg-{messageId}");
        return m;
    }

    private static MongoChannelMemberReadModel MakeChannelMember(long userId, long channelId, bool left)
    {
        var m = new MongoChannelMemberReadModel();
        SetProp(m, nameof(ChannelMemberReadModel.Id), $"{channelId}_{userId}");
        SetProp(m, nameof(ChannelMemberReadModel.UserId), userId);
        SetProp(m, nameof(ChannelMemberReadModel.ChannelId), channelId);
        SetProp(m, nameof(ChannelMemberReadModel.Left), left);
        return m;
    }

    private sealed class StubFileReferenceHelper : IFileReferenceHelper
    {
        public Exception? ThrowOnCheck { get; set; }
        public FileReferenceMode Mode => FileReferenceMode.Enforce;
        public byte[] Create(AccessHashType type, long id) => [1, 2, 3];
        public FileReferenceState Validate(ReadOnlySpan<byte> reference, AccessHashType type, long id) => FileReferenceState.Valid;
        public void Check(ReadOnlySpan<byte> reference, AccessHashType type, long id, int? index = null, bool isCover = false)
        {
            if (ThrowOnCheck != null) throw ThrowOnCheck;
        }
    }

    private static DialogReadModel MakeDialog(long ownerId, PeerType peerType, long peerId, int topMessage, int creationTime)
    {
        var d = new DialogReadModel();
        SetProp(d, nameof(DialogReadModel.Id), $"{ownerId}_{peerId}");
        SetProp(d, nameof(DialogReadModel.OwnerId), ownerId);
        SetProp(d, nameof(DialogReadModel.ToPeerType), peerType);
        SetProp(d, nameof(DialogReadModel.ToPeerId), peerId);
        SetProp(d, nameof(DialogReadModel.TopMessage), topMessage);
        SetProp(d, nameof(DialogReadModel.CreationTime), DateTimeOffset.FromUnixTimeSeconds(creationTime).UtcDateTime);
        return d;
    }

    private static void SetProp<T>(T target, string propName, object? value)
    {
        for (var t = typeof(T); t != null; t = t.BaseType)
        {
            var prop = t.GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (prop?.SetMethod != null)
            {
                prop.SetValue(target, value);
                return;
            }
        }

        throw new InvalidOperationException($"Writable property '{propName}' not found on '{typeof(T).FullName}'.");
    }

    private sealed class FakeQueryOnlyStore<T>(IEnumerable<T> items) : IQueryOnlyReadModelStore<T>
        where T : class, IReadModel
    {
        private readonly List<T> _items = items.ToList();

        public IQueryable<T> GetAll() => _items.AsQueryable();

        public Task<IReadOnlyCollection<T>> FindAsync(
            Expression<Func<T, bool>> filter,
            int skip = 0,
            int limit = 0,
            SortOptions<T>? sort = null,
            CancellationToken cancellationToken = default)
        {
            IEnumerable<T> seq = _items.Where(filter.Compile());
            seq = ApplySort(seq, sort);
            if (skip > 0) seq = seq.Skip(skip);
            if (limit > 0) seq = seq.Take(limit);
            return Task.FromResult<IReadOnlyCollection<T>>(seq.ToList());
        }

        public Task<IReadOnlyCollection<TResult>> FindAsync<TResult>(
            Expression<Func<T, bool>> filter,
            Expression<Func<T, TResult>> createResult,
            int skip = 0,
            int limit = 0,
            SortOptions<T>? sort = null,
            CancellationToken cancellationToken = default)
        {
            IEnumerable<T> seq = _items.Where(filter.Compile());
            seq = ApplySort(seq, sort);
            if (skip > 0) seq = seq.Skip(skip);
            if (limit > 0) seq = seq.Take(limit);
            return Task.FromResult<IReadOnlyCollection<TResult>>(seq.Select(createResult.Compile()).ToList());
        }

        public Task<T?> FirstOrDefaultAsync(Expression<Func<T, bool>> filter, CancellationToken cancellationToken = default)
            => Task.FromResult(_items.FirstOrDefault(filter.Compile()));

        public Task<TResult?> FirstOrDefaultAsync<TResult>(
            Expression<Func<T, bool>> filter,
            Expression<Func<T, TResult>> createResult,
            SortOptions<T>? sort = null,
            CancellationToken cancellationToken = default)
        {
            IEnumerable<T> seq = _items.Where(filter.Compile());
            seq = ApplySort(seq, sort);
            var first = seq.FirstOrDefault();
            return Task.FromResult(first == null ? default : createResult.Compile()(first));
        }

        public Task<long> CountAsync(Expression<Func<T, bool>> filter, CancellationToken cancellationToken = default)
            => Task.FromResult(_items.LongCount(filter.Compile()));

        public Task<List<TResult>> GroupByAsync<TKey, TResult>(
            Expression<Func<T, bool>>? filter,
            Expression<Func<T, TKey>> keySelector,
            Expression<Func<IGrouping<TKey, T>, TResult>> resultSelector)
        {
            IEnumerable<T> seq = filter != null ? _items.Where(filter.Compile()) : _items;
            return Task.FromResult(seq.GroupBy(keySelector.Compile()).Select(resultSelector.Compile()).ToList());
        }

        private static IEnumerable<T> ApplySort(IEnumerable<T> seq, SortOptions<T>? sort)
        {
            if (sort == null) return seq;
            IOrderedEnumerable<T>? ordered = null;
            foreach (var item in sort.GetAll())
            {
                var keyFn = item.Sort.Compile();
                ordered = ordered == null
                    ? (item.SortType == SortType.Ascending ? seq.OrderBy(keyFn) : seq.OrderByDescending(keyFn))
                    : (item.SortType == SortType.Ascending ? ordered.ThenBy(keyFn) : ordered.ThenByDescending(keyFn));
            }

            return ordered ?? seq;
        }
    }

    private static IDeviceReadModel MockDevice(long permAuthKeyId, int dateCreated, bool isActive, string ip = "")
    {
        var m = new Mock<IDeviceReadModel>();
        m.SetupGet(d => d.PermAuthKeyId).Returns(permAuthKeyId);
        m.SetupGet(d => d.DateCreated).Returns(dateCreated);
        m.SetupGet(d => d.DateActive).Returns(dateCreated);
        m.SetupGet(d => d.IsActive).Returns(isActive);
        m.SetupGet(d => d.Ip).Returns(ip);
        return m.Object;
    }

    private static async Task<TResult> InvokeAsync<TResult>(object handler, long userId, object request)
    {
        var input = new Mock<IRequestInput>(MockBehavior.Loose);
        input.SetupGet(i => i.UserId).Returns(userId);
        input.SetupGet(i => i.Layer).Returns(222);
        input.SetupGet(i => i.PermAuthKeyId).Returns(42L);
        input.SetupGet(i => i.AccessHashKeyId).Returns(100L);
        var method = handler.GetType().GetMethod("HandleCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task<TResult>)method.Invoke(handler, [input.Object, request])!;
        return await task;
    }
}
