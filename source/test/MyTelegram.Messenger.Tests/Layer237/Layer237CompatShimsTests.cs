using System.Text;
using System.Text.Json;
using EventFlow;
using EventFlow.Aggregates;
using EventFlow.Aggregates.ExecutionResults;
using EventFlow.Commands;
using EventFlow.Core;
using EventFlow.Exceptions;
using EventFlow.Extensions;
using EventFlow.MongoDB.EventStore;
using EventFlow.MongoDB.Extensions;
using EventFlow.Queries;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Moq;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.ChatInvite;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Domain.Aggregates.Pts;
using MyTelegram.Domain.Aggregates.Temp;
using MyTelegram.Domain.Sagas;
using MyTelegram.Domain.Sagas.Events;
using MyTelegram.Domain.Sagas.Identities;
using MyTelegram.EventBus;
using MyTelegram.EventFlow.MongoDB;
using MyTelegram.EventFlow.MongoDB.Extensions;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Converters.ConverterServices.Channels;
using MyTelegram.Messenger.Converters.ConverterServices.Messages;
using MyTelegram.Messenger.Handlers.LatestLayer.Channels;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Handlers.LatestLayer.Updates;
using MyTelegram.Messenger.NativeAot;
using MyTelegram.Messenger.QueryServer.DomainEventHandlers;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Business;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.SecretChat;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.StarsSubscriptions;
using MyTelegram.Messenger.Services.Takeout;
using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Messenger.Tests.SecretChat;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Messenger.Tests.TestDoubles;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.ReadModel.MongoDB;
using MyTelegram.Schema;
using MyTelegram.Schema.Channels;
using MyTelegram.Schema.Extensions;
using MyTelegram.Schema.Messages;
using MyTelegram.Schema.Payments;
using MyTelegram.Schema.Updates;
using MyTelegram.Services.Extensions;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Layer237;

/// <summary>
/// Regression tests for Layer 237 backward-compatibility shims and protocol changes:
/// <list type="bullet">
///   <item><c>BotVerificationDocument</c> &amp; <c>BotVerifierSettingsDocument</c> legacy plain-string + rich <c>ITextWithEntities</c></item>
///   <item><c>GetDifferenceHandler</c> monotonic <c>PtsForAuthKeyId</c> cursor advancement without session-server ACK callbacks</item>
///   <item><c>TakeoutSessionResolver</c> via Redis <c>TakeoutCacheItem</c> and MongoDB fallback</item>
///   <item><c>JoinChannelHandler</c> / <c>ImportChatInviteHandler</c> <c>IChatInviteJoinResult</c> &amp; <c>TChatInviteJoinResultOk</c> wrapping</item>
///   <item><c>ComposeMessageWithAIHandler</c> <c>IInputAiComposeTone</c> mapping and <c>GetStarGiftWithdrawalUrlHandler</c> <c>TmpPassword</c> validation</item>
/// </list>
/// </summary>
public class Layer237CompatShimsTests
{
    private const long UserId = 2_370_001;
    private const long ChannelId = 800_237_001;
    private const long PermAuthKeyId = 77_237L;
    private const long BotId = 2_370_099;

    // ------------------------------------------------------------------
    // 1. BotVerificationDocument & BotVerifierSettingsDocument
    // ------------------------------------------------------------------

    [Fact]
    public void BotVerificationDocument_reads_legacy_plain_string_doc_without_EntitiesBytes()
    {
        // Simulate a pre-Layer-237 MongoDB document that has no EntitiesBytes field at all.
        var rawBson = new BsonDocument
        {
            ["_id"] = "verification-user-2370001",
            ["BotId"] = BotId,
            ["Icon"] = 5_350_513_349_223_189_212L,
            ["Company"] = "Acme Corp",
            ["Description"] = "Verified by Acme Corp",
            ["UserId"] = UserId,
            ["ChannelId"] = 0L
        };

        var doc = BsonSerializer.Deserialize<BotVerificationDocument>(rawBson);
        doc.EntitiesBytes.ShouldBeNull();

        var tl = doc.ToBotVerification();
        tl.BotId.ShouldBe(BotId);
        tl.Icon.ShouldBe(5_350_513_349_223_189_212L);
        var desc = tl.Description.ShouldBeOfType<TTextWithEntities>();
        desc.Text.ShouldBe("Verified by Acme Corp");
        desc.Entities.ShouldBeEmpty();
    }

    [Fact]
    public void BotVerificationDocument_roundtrips_rich_TextWithEntities()
    {
        var entities = new TVector<IMessageEntity>(
            new TMessageEntityBold { Offset = 0, Length = 8 },
            new TMessageEntityTextUrl { Offset = 12, Length = 9, Url = "https://acme.example" });

        var doc = new BotVerificationDocument
        {
            Id = "verification-user-2370001",
            BotId = BotId,
            Icon = 999_111L,
            Company = "Acme Corp",
            Description = "Verified by Acme Corp",
            EntitiesBytes = BotVerificationDocument.SerializeEntities(entities),
            UserId = UserId
        };

        doc.EntitiesBytes.ShouldNotBeNull();
        var tl = doc.ToBotVerification();
        var desc = tl.Description.ShouldBeOfType<TTextWithEntities>();
        desc.Text.ShouldBe("Verified by Acme Corp");
        desc.Entities.Count.ShouldBe(2);
        var bold = desc.Entities[0].ShouldBeOfType<TMessageEntityBold>();
        bold.Offset.ShouldBe(0);
        bold.Length.ShouldBe(8);
        var link = desc.Entities[1].ShouldBeOfType<TMessageEntityTextUrl>();
        link.Offset.ShouldBe(12);
        link.Length.ShouldBe(9);
        link.Url.ShouldBe("https://acme.example");
    }

    [Fact]
    public void BotVerifierSettingsDocument_reads_legacy_plain_string_rich_entities_and_empty_descriptions()
    {
        // Null/empty description -> null
        new BotVerifierSettingsDocument { BotId = BotId, CustomDescription = null }
            .ToCustomDescriptionTextWithEntities().ShouldBeNull();
        new BotVerifierSettingsDocument { BotId = BotId, CustomDescription = "" }
            .ToCustomDescriptionTextWithEntities().ShouldBeNull();

        // Legacy MongoDB doc without CustomDescriptionEntitiesBytes -> plain text with empty entities
        var legacyBson = new BsonDocument
        {
            ["BotId"] = BotId,
            ["Icon"] = 12345L,
            ["Company"] = "Acme",
            ["CustomDescription"] = "Official partner",
            ["CanModifyCustomDescription"] = true
        };
        var legacy = BsonSerializer.Deserialize<BotVerifierSettingsDocument>(legacyBson);
        legacy.CustomDescriptionEntitiesBytes.ShouldBeNull();
        var legacyDesc = legacy.ToCustomDescriptionTextWithEntities().ShouldBeOfType<TTextWithEntities>();
        legacyDesc.Text.ShouldBe("Official partner");
        legacyDesc.Entities.ShouldBeEmpty();

        // Rich Layer 237 doc with entities preserved
        var rich = new BotVerifierSettingsDocument
        {
            BotId = BotId,
            Icon = 12345L,
            Company = "Acme",
            CustomDescription = "Official partner",
            CustomDescriptionEntitiesBytes = BotVerificationDocument.SerializeEntities(
                new TVector<IMessageEntity>(new TMessageEntityItalic { Offset = 0, Length = 8 }))
        };
        var richDesc = rich.ToCustomDescriptionTextWithEntities().ShouldBeOfType<TTextWithEntities>();
        richDesc.Text.ShouldBe("Official partner");
        var italic = richDesc.Entities.ShouldHaveSingleItem().ShouldBeOfType<TMessageEntityItalic>();
        italic.Offset.ShouldBe(0);
        italic.Length.ShouldBe(8);
    }

    // ------------------------------------------------------------------
    // 2. GetDifferenceHandler monotonic PtsForAuthKeyId advancement
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetDifferenceHandler_advances_PtsForAuthKeyId_GlobalSeqNo_monotonically_without_session_server_ACK()
    {
        var published = new List<UpdatePtsForAuthKeyIdCommand>();
        var commandBus = new Mock<ICommandBus>();
        commandBus.Setup(b => b.PublishAsync(It.IsAny<UpdatePtsForAuthKeyIdCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<PtsAggregate, PtsId, IExecutionResult>, CancellationToken>((cmd, _) =>
                published.Add((UpdatePtsForAuthKeyIdCommand)cmd))
            .ReturnsAsync(ExecutionResult.Success());

        var queryProcessor = new DifferenceAdvanceQueryProcessor(
            authKeyGlobalSeqNo: 100,
            authKeyPts: 5,
            channelUpdates:
            [
                new StubUpdatesReadModel { OwnerPeerId = ChannelId, GlobalSeqNo = 105, UpdatesType = UpdatesType.Updates },
                new StubUpdatesReadModel { OwnerPeerId = ChannelId, GlobalSeqNo = 112, UpdatesType = UpdatesType.Updates }
            ]);

        var handler = CreateGetDifferenceHandler(queryProcessor, commandBus.Object);
        await handler.HandleAsync(
            SecretChatTestHarness.Input(UserId, PermAuthKeyId),
            new RequestGetDifference { Pts = 5, Date = 1_700_000_000, Qts = 0 });

        var cmd = published.ShouldHaveSingleItem();
        cmd.PeerId.ShouldBe(UserId);
        cmd.PermAuthKeyId.ShouldBe(PermAuthKeyId);
        cmd.GlobalSeqNo.ShouldBe(112);
        cmd.Pts.ShouldBe(0); // Pts did not advance beyond authKeyPts=5
    }

    [Fact]
    public async Task GetDifferenceHandler_does_not_regress_cursor_or_publish_when_PermAuthKeyId_is_zero_and_swallows_concurrency_conflicts()
    {
        // Case A: updates are NOT newer than current cursor -> no UpdatePtsForAuthKeyIdCommand published
        var published = new List<UpdatePtsForAuthKeyIdCommand>();
        var commandBus = new Mock<ICommandBus>();
        commandBus.Setup(b => b.PublishAsync(It.IsAny<UpdatePtsForAuthKeyIdCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<PtsAggregate, PtsId, IExecutionResult>, CancellationToken>((cmd, _) =>
                published.Add((UpdatePtsForAuthKeyIdCommand)cmd))
            .ReturnsAsync(ExecutionResult.Success());

        var staleQuery = new DifferenceAdvanceQueryProcessor(
            authKeyGlobalSeqNo: 200,
            authKeyPts: 10,
            channelUpdates:
            [
                new StubUpdatesReadModel { OwnerPeerId = ChannelId, GlobalSeqNo = 150, UpdatesType = UpdatesType.Updates }
            ]);

        var handler = CreateGetDifferenceHandler(staleQuery, commandBus.Object);
        await handler.HandleAsync(
            SecretChatTestHarness.Input(UserId, PermAuthKeyId),
            new RequestGetDifference { Pts = 10, Date = 1_700_000_000, Qts = 0 });
        published.ShouldBeEmpty();

        // Case B: PermAuthKeyId == 0 -> never publishes UpdatePtsForAuthKeyIdCommand
        var forwardQuery = new DifferenceAdvanceQueryProcessor(
            authKeyGlobalSeqNo: 100,
            authKeyPts: 5,
            channelUpdates:
            [
                new StubUpdatesReadModel { OwnerPeerId = ChannelId, GlobalSeqNo = 150, UpdatesType = UpdatesType.Updates }
            ]);
        var zeroKeyHandler = CreateGetDifferenceHandler(forwardQuery, commandBus.Object);
        await zeroKeyHandler.HandleAsync(
            SecretChatTestHarness.Input(UserId, permAuthKeyId: 0),
            new RequestGetDifference { Pts = 5, Date = 1_700_000_000, Qts = 0 });
        published.ShouldBeEmpty();

        // Case C: OptimisticConcurrencyException from concurrent getDifference is swallowed gracefully
        var conflictingBus = new Mock<ICommandBus>();
        conflictingBus.Setup(b => b.PublishAsync(It.IsAny<UpdatePtsForAuthKeyIdCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OptimisticConcurrencyException("concurrent cursor advance"));

        var concurrentHandler = CreateGetDifferenceHandler(forwardQuery, conflictingBus.Object);
        var result = await concurrentHandler.HandleAsync(
            SecretChatTestHarness.Input(UserId, PermAuthKeyId),
            new RequestGetDifference { Pts = 5, Date = 1_700_000_000, Qts = 0 });
        Unwrap<TDifferenceEmpty>(result).ShouldNotBeNull();
    }

    // ------------------------------------------------------------------
    // 3. TakeoutSessionResolver (Redis TakeoutCacheItem + MongoDB fallback)
    // ------------------------------------------------------------------

    [Fact]
    public async Task TakeoutSessionResolver_returns_null_when_TakeoutId_is_zero_and_prefers_Redis_TakeoutCacheItem()
    {
        var cache = new Mock<ICacheManager<TakeoutCacheItem>>();
        cache.Setup(c => c.GetAsync(TakeoutCacheItem.GetCacheKey(UserId)))
            .ReturnsAsync(new TakeoutCacheItem(
                Contacts: true,
                MessageUsers: true,
                MessageChats: false,
                MessageMegagroups: true,
                MessageChannels: false,
                Files: true,
                FileMaxSize: 5_242_880L,
                TakeoutId: 888_123L,
                UserId: UserId,
                CreatedAt: 1_700_000_000,
                LastActiveAt: 1_700_000_100));

        // Strict mock ensures MongoDB is NOT touched on Redis cache hit.
        var strictDb = new Mock<IMongoDatabase>(MockBehavior.Strict);
        var resolver = new TakeoutSessionResolver(strictDb.Object, cache.Object);

        (await resolver.ResolveAsync(CreateInput(UserId, takeoutId: 0))).ShouldBeNull();

        var scope = await resolver.ResolveAsync(CreateInput(UserId, takeoutId: 888_123L));
        scope.ShouldNotBeNull();
        scope!.TakeoutId.ShouldBe(888_123L);
        scope.Contacts.ShouldBeTrue();
        scope.MessageUsers.ShouldBeTrue();
        scope.MessageChats.ShouldBeFalse();
        scope.MessageMegagroups.ShouldBeTrue();
        scope.MessageChannels.ShouldBeFalse();
        scope.Files.ShouldBeTrue();
        scope.FileMaxSize.ShouldBe(5_242_880L);

        // In-process TakeoutContext takes precedence over input.TakeoutId
        using (TakeoutContext.Enter(new TakeoutSessionScope(999_001L, Contacts: false, MessageChannels: true)))
        {
            var ambient = await resolver.ResolveAsync(CreateInput(UserId, takeoutId: 888_123L));
            ambient.ShouldNotBeNull();
            ambient!.TakeoutId.ShouldBe(999_001L);
            ambient.MessageChannels.ShouldBeTrue();
        }
    }

    [RequiresMongoDbFact]
    public async Task TakeoutSessionResolver_falls_back_to_MongoDB_on_cache_miss_or_mismatch_and_rejects_expired_sessions()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var sessions = mongo.Database.GetCollection<BsonDocument>("takeout_sessions");

        await sessions.InsertManyAsync([
            new BsonDocument
            {
                ["_id"] = 555_001L,
                ["UserId"] = UserId,
                ["Active"] = true,
                ["ExpiresAt"] = DateTime.UtcNow.AddHours(2),
                ["Contacts"] = true,
                ["MessageUsers"] = true,
                ["MessageChats"] = true,
                ["MessageMegagroups"] = false,
                ["MessageChannels"] = true,
                ["Files"] = true,
                ["FileMaxSize"] = 10_485_760L
            },
            new BsonDocument
            {
                ["_id"] = 555_002L,
                ["UserId"] = UserId,
                ["Active"] = true,
                ["ExpiresAt"] = DateTime.UtcNow.AddMinutes(-5), // expired
                ["Contacts"] = true
            },
            new BsonDocument
            {
                ["_id"] = 555_003L,
                ["UserId"] = UserId,
                ["Active"] = false, // finished
                ["ExpiresAt"] = DateTime.UtcNow.AddHours(2),
                ["Contacts"] = true
            }
        ]);

        // Redis has a stale/different TakeoutId -> must fall back to MongoDB
        var cache = new Mock<ICacheManager<TakeoutCacheItem>>();
        cache.Setup(c => c.GetAsync(TakeoutCacheItem.GetCacheKey(UserId)))
            .ReturnsAsync(new TakeoutCacheItem(false, false, false, false, false, false, null, TakeoutId: 111L, UserId: UserId, 0, 0));

        var resolver = new TakeoutSessionResolver(mongo.Database, cache.Object);

        var active = await resolver.ResolveAsync(CreateInput(UserId, takeoutId: 555_001L));
        active.ShouldNotBeNull();
        active!.TakeoutId.ShouldBe(555_001L);
        active.Contacts.ShouldBeTrue();
        active.MessageUsers.ShouldBeTrue();
        active.MessageChats.ShouldBeTrue();
        active.MessageMegagroups.ShouldBeFalse();
        active.MessageChannels.ShouldBeTrue();
        active.Files.ShouldBeTrue();
        active.FileMaxSize.ShouldBe(10_485_760L);

        // Expired, inactive, and missing sessions throw 400 TAKEOUT_INVALID
        foreach (var invalidId in new[] { 555_002L, 555_003L, 999_999L })
        {
            var ex = await Should.ThrowAsync<RpcException>(() =>
                resolver.ResolveAsync(CreateInput(UserId, takeoutId: invalidId)));
            ex.RpcError.ErrorCode.ShouldBe(400);
            ex.RpcError.Message.ShouldBe("TAKEOUT_INVALID");
        }
    }

    // ------------------------------------------------------------------
    // 4. JoinChannelHandler, ImportChatInviteHandler & TChatInviteJoinResultOk
    // ------------------------------------------------------------------

    [Fact]
    public async Task JoinChannelHandler_and_ImportChatInviteHandler_implement_IChatInviteJoinResult_contract_and_dispatch_commands()
    {
        typeof(JoinChannelHandler).BaseType.ShouldBe(
            typeof(RpcResultObjectHandler<RequestJoinChannel, IChatInviteJoinResult>));
        typeof(ImportChatInviteHandler).BaseType.ShouldBe(
            typeof(RpcResultObjectHandler<RequestImportChatInvite, IChatInviteJoinResult>));

        // JoinChannelHandler publishes StartJoinChannelCommand on a public broadcast channel
        var joinCmds = new List<StartJoinChannelCommand>();
        var joinBus = new Mock<ICommandBus>();
        joinBus.Setup(b => b.PublishAsync(It.IsAny<StartJoinChannelCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<TempAggregate, TempId, IExecutionResult>, CancellationToken>((c, _) =>
                joinCmds.Add((StartJoinChannelCommand)c))
            .ReturnsAsync(ExecutionResult.Success());

        var channelRm = new Mock<IChannelReadModel>(MockBehavior.Loose);
        channelRm.SetupGet(c => c.ChannelId).Returns(ChannelId);
        channelRm.SetupGet(c => c.UserName).Returns("public_news");
        channelRm.SetupGet(c => c.Broadcast).Returns(true);
        channelRm.SetupGet(c => c.TopMessageId).Returns(42);
        channelRm.SetupGet(c => c.AdminList).Returns([new ChatAdmin(9001L, true, 9001L, new ChatAdminRights(), "Admin")]);

        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(a => a.GetAsync(ChannelId)).ReturnsAsync(channelRm.Object);

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetChannelMemberByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IChannelMemberReadModel?)null);

        var resolver = new Mock<IChannelInputResolver>();
        resolver.Setup(r => r.ResolveChannelIdAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputChannel>()))
            .ReturnsAsync(ChannelId);

        var joinHandler = new JoinChannelHandler(
            joinBus.Object,
            channelApp.Object,
            qp.Object,
            CreateMockMongo(),
            Mock.Of<IPremiumLimitGuard>(),
            resolver.Object, null!);

        var joinRes = await joinHandler.HandleAsync(CreateInput(UserId), new RequestJoinChannel
        {
            Channel = new TInputChannel { ChannelId = ChannelId, AccessHash = 1 }
        });
        joinRes.ShouldBeNull(); // completed asynchronously via saga -> TChatInviteJoinResultOk
        joinCmds.ShouldHaveSingleItem().ChannelId.ShouldBe(ChannelId);

        // ImportChatInviteHandler publishes ImportChatInviteCommand on a valid invite link
        var importCmds = new List<ImportChatInviteCommand>();
        var importBus = new Mock<ICommandBus>();
        importBus.Setup(b => b.PublishAsync(It.IsAny<ImportChatInviteCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<ChatInviteAggregate, ChatInviteId, IExecutionResult>, CancellationToken>((c, _) =>
                importCmds.Add((ImportChatInviteCommand)c))
            .ReturnsAsync(ExecutionResult.Success());

        var inviteRm = new Mock<IChatInviteReadModel>(MockBehavior.Loose);
        inviteRm.SetupGet(i => i.PeerId).Returns(ChannelId);
        inviteRm.SetupGet(i => i.InviteId).Returns(77L);
        inviteRm.SetupGet(i => i.AdminId).Returns(9001L);
        inviteRm.SetupGet(i => i.Link).Returns("validhash237");

        qp.Setup(q => q.ProcessAsync(It.IsAny<GetChatInviteByLinkQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(inviteRm.Object);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetJoinRequestQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IJoinChannelRequestReadModel?)null);

        var inviteConverter = new Mock<IChatInviteExportedConverterService>();
        inviteConverter.Setup(c => c.ToExportedChatInvite(It.IsAny<IChatInviteReadModel>()))
            .Returns(new TChatInviteExported { Link = "https://t.me/+validhash237", AdminId = 9001L, Date = 1_700_000_000 });

        var importHandler = new ImportChatInviteHandler(
            importBus.Object,
            channelApp.Object,
            qp.Object,
            Mock.Of<IStarsSubscriptionService>(),
            Mock.Of<IChatInvitePeekService>(),
            inviteConverter.Object,
            CreateMockMongo(),
            Mock.Of<IPremiumLimitGuard>(), null!);

        var importRes = await importHandler.HandleAsync(CreateInput(UserId), new RequestImportChatInvite
        {
            Hash = "validhash237"
        });
        importRes.ShouldBeNull(); // completed asynchronously via saga -> TChatInviteJoinResultOk
        importCmds.ShouldHaveSingleItem().AggregateId.ShouldBe(ChatInviteId.Create(ChannelId, 77L));
    }

    [Fact]
    public async Task ChannelDomainEventHandler_wraps_join_and_import_RPC_results_in_TChatInviteJoinResultOk()
    {
        var rpcResults = new List<IObject>();
        var pushedUpdates = new List<IObject>();

        var sender = new Mock<IObjectMessageSender>();
        sender.Setup(s => s.SendRpcMessageToClientAsync(It.IsAny<RequestInfo>(), It.IsAny<TChatInviteJoinResultOk>(), It.IsAny<int>()))
            .Callback<RequestInfo, TChatInviteJoinResultOk, int>((_, data, _) => rpcResults.Add(data))
            .Returns(Task.CompletedTask);
        sender.Setup(s => s.PushMessageToPeerAsync(
                It.IsAny<Peer>(), It.IsAny<IUpdates>(), It.IsAny<long?>(), It.IsAny<long?>(),
                It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int?>(),
                It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()))
            .Callback<Peer, IUpdates, long?, long?, long?, long?, int, int?, long, PushData?, List<long>?>((_, data, _, _, _, _, _, _, _, _, _) =>
                pushedUpdates.Add(data))
            .Returns(Task.CompletedTask);

        var chatConverter = new Mock<IChatConverterService>();
        chatConverter.Setup(c => c.GetChannelAsync(It.IsAny<IRequestWithAccessHashKeyId>(), ChannelId, false, false, true))
            .ReturnsAsync(new TChannel { Id = ChannelId, Title = "Layer237 Broadcast", Broadcast = true, Photo = new TChatPhotoEmpty() });

        var idGen = new Mock<IIdGenerator>();
        idGen.Setup(g => g.NextLongIdAsync(IdType.GlobalSeqNo, It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1001L);

        var handler = new ChannelDomainEventHandler(
            sender.Object,
            UpdateTestBus.Create(),
            Mock.Of<IQueryProcessor>(),
            idGen.Object,
            Mock.Of<IAckCacheService>(),
            Mock.Of<IUserAppService>(),
            Mock.Of<IPhotoAppService>(),
            Mock.Of<IChannelAppService>(),
            Mock.Of<IChatEventCacheHelper>(),
            chatConverter.Object,
            Mock.Of<IChatInviteExportedConverterService>(),
            Mock.Of<IUserConverterService>(),
            Mock.Of<IUpdatesConverterService>(),
            Mock.Of<IBotUpdatesSender>(),
            Mock.Of<IChannelBoostLevelCache>(),
            Mock.Of<IEventBus>());

        var reqInfo = RequestInfo.Empty with { UserId = UserId, PermAuthKeyId = PermAuthKeyId, ReqMsgId = 5001L, Layer = 237 };

        // 1. JoinChannelCompletedSagaEvent (broadcast channel)
        var joinSagaId = new JoinChannelSagaId($"joinchannelsaga-{Guid.NewGuid()}");
        var joinDomainEvent = new DomainEvent<JoinChannelSaga, JoinChannelSagaId, JoinChannelCompletedSagaEvent>(
            new JoinChannelCompletedSagaEvent(reqInfo, ChannelId, broadcast: true),
            new Metadata(), DateTimeOffset.UtcNow, joinSagaId, 1);

        await handler.HandleAsync(joinDomainEvent, CancellationToken.None);

        var joinOk = rpcResults.ShouldHaveSingleItem().ShouldBeOfType<TChatInviteJoinResultOk>();
        var joinUpdates = joinOk.Updates.ShouldBeOfType<TUpdates>();
        joinUpdates.Updates.ShouldHaveSingleItem().ShouldBeOfType<TUpdateChannel>().ChannelId.ShouldBe(ChannelId);
        joinUpdates.Chats.ShouldHaveSingleItem().ShouldBeOfType<TChannel>().Id.ShouldBe(ChannelId);
        pushedUpdates.ShouldHaveSingleItem().ShouldBeOfType<TUpdates>();

        // 2. ImportChatInviteCompletedSagaEvent (broadcast channel)
        rpcResults.Clear();
        pushedUpdates.Clear();

        var importSagaId = new ImportChatInviteSagaId($"importchatinvitesaga-{Guid.NewGuid()}");
        var importDomainEvent = new DomainEvent<ImportChatInviteSaga, ImportChatInviteSagaId, ImportChatInviteCompletedSagaEvent>(
            new ImportChatInviteCompletedSagaEvent(reqInfo, ChannelId, broadcast: true),
            new Metadata(), DateTimeOffset.UtcNow, importSagaId, 1);

        await handler.HandleAsync(importDomainEvent, CancellationToken.None);

        var importOk = rpcResults.ShouldHaveSingleItem().ShouldBeOfType<TChatInviteJoinResultOk>();
        importOk.Updates.ShouldBeOfType<TUpdates>().Chats.ShouldHaveSingleItem().ShouldBeOfType<TChannel>().Id.ShouldBe(ChannelId);
        pushedUpdates.ShouldHaveSingleItem().ShouldBeOfType<TUpdates>();
    }

    [Fact]
    public async Task MessageDomainEventHandler_wraps_supergroup_join_RPC_results_in_TChatInviteJoinResultOk()
    {
        var rpcResults = new List<IObject>();

        var sender = new Mock<IObjectMessageSender>();
        sender.Setup(s => s.SendRpcMessageToClientAsync(It.IsAny<RequestInfo>(), It.IsAny<TChatInviteJoinResultOk>(), It.IsAny<int>()))
            .Callback<RequestInfo, TChatInviteJoinResultOk, int>((_, data, _) => rpcResults.Add(data))
            .Returns(Task.CompletedTask);
        sender.Setup(s => s.PushMessageToPeerAsync(
                It.IsAny<Peer>(), It.IsAny<IUpdates>(), It.IsAny<long?>(), It.IsAny<long?>(),
                It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int?>(),
                It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()))
            .Returns(Task.CompletedTask);

        var joinConverter = new Mock<IJoinChannelConverterService>();
        joinConverter.Setup(j => j.ToJoinChannelUpdates(It.IsAny<SendOutboxMessageCompletedSagaEvent>()))
            .Returns(() => new TUpdates { Updates = [], Chats = [], Users = [], Date = 1_700_000_000 });
        joinConverter.Setup(j => j.ToJoinChannelUpdates(It.IsAny<long>(), It.IsAny<SendOutboxMessageCompletedSagaEvent>()))
            .Returns(() => new TUpdates { Updates = [], Chats = [], Users = [], Date = 1_700_000_000 });

        var userConverter = new Mock<IUserConverterService>();
        userConverter.Setup(u => u.GetUserAsync(It.IsAny<IRequestWithAccessHashKeyId>(), UserId, true, false))
            .ReturnsAsync(new TUser { Id = UserId, FirstName = "Joiner" });
        userConverter.Setup(u => u.GetUserAsync(It.IsAny<IRequestWithAccessHashKeyId>(), UserId, false, false))
            .ReturnsAsync(new TUser { Id = UserId, FirstName = "Joiner" });
        userConverter.Setup(u => u.GetUserListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(), true, false))
            .ReturnsAsync([new TUser { Id = UserId, FirstName = "Joiner" }]);

        var chatConverter = new Mock<IChatConverterService>();
        chatConverter.Setup(c => c.GetChannelAsync(It.IsAny<IRequestWithAccessHashKeyId>(), ChannelId, false, false, true))
            .ReturnsAsync(new TChannel { Id = ChannelId, Title = "Supergroup", Megagroup = true, Photo = new TChatPhotoEmpty() });

        var idGen = new Mock<IIdGenerator>();
        idGen.Setup(g => g.NextLongIdAsync(IdType.GlobalSeqNo, It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(2002L);

        var handler = new MessageDomainEventHandler(
            sender.Object,
            UpdateTestBus.Create(),
            idGen.Object,
            Mock.Of<IAckCacheService>(),
            Mock.Of<IChatEventCacheHelper>(),
            NullLogger<MessageDomainEventHandler>.Instance,
            Mock.Of<IQueryProcessor>(),
            Mock.Of<IUpdatesConverterService>(),
            Mock.Of<IMessageConverterService>(),
            Mock.Of<IBusinessBotNotifier>(),
            userConverter.Object,
            chatConverter.Object,
            Mock.Of<IChannelAppService>(),
            Mock.Of<ISendMessageConverterService>(),
            Mock.Of<IEditMessageConverterService>(),
            Mock.Of<IInviteToChannelConverterService>(),
            joinConverter.Object,
            Mock.Of<IPhotoAppService>(),
            new MessagePushDataBuilder(Mock.Of<IUserAppService>()),
            Mock.Of<IMongoDatabase>(),
            Mock.Of<IBotGroupPrivacyFilter>(), Mock.Of<IGuestChatDispatcher>());

        var reqInfo = RequestInfo.Empty with { UserId = UserId, PermAuthKeyId = PermAuthKeyId, ReqMsgId = 6001L, Layer = 237 };
        var joinBySelfItem = new MessageItem(
            new Peer(PeerType.Channel, ChannelId),
            new Peer(PeerType.Channel, ChannelId),
            new Peer(PeerType.User, UserId),
            UserId,
            MessageId: 10,
            Message: string.Empty,
            Date: 1_700_000_000,
            RandomId: 123L,
            IsOut: true,
            SendMessageType: SendMessageType.MessageService,
            MessageType: MessageType.Text,
            MessageSubType: MessageSubType.ChatJoinBySelf,
            Pts: 10);

        var sagaId = new SendMessageSagaId($"sendmessagesaga-{Guid.NewGuid()}");
        var selfEvent = new DomainEvent<SendMessageSaga, SendMessageSagaId, SendOutboxMessageCompletedSagaEvent>(
            new SendOutboxMessageCompletedSagaEvent(reqInfo, [joinBySelfItem], null, false, false, null),
            new Metadata(), DateTimeOffset.UtcNow, sagaId, 1);

        await handler.HandleAsync(selfEvent, CancellationToken.None);

        var selfOk = rpcResults.ShouldHaveSingleItem().ShouldBeOfType<TChatInviteJoinResultOk>();
        var selfUpdates = selfOk.Updates.ShouldBeOfType<TUpdates>();
        selfUpdates.Chats.OfType<TChannel>().ShouldContain(ch => ch.Id == ChannelId);
        selfUpdates.Users.OfType<TUser>().ShouldContain(tu => tu.Id == UserId);

        // ChatJoinByLink also wraps its RPC result in TChatInviteJoinResultOk
        rpcResults.Clear();
        var linkEvent = new DomainEvent<SendMessageSaga, SendMessageSagaId, SendOutboxMessageCompletedSagaEvent>(
            new SendOutboxMessageCompletedSagaEvent(
                reqInfo,
                [joinBySelfItem with { MessageSubType = MessageSubType.ChatJoinByLink }],
                null, false, false, null),
            new Metadata(), DateTimeOffset.UtcNow, sagaId, 2);

        await handler.HandleAsync(linkEvent, CancellationToken.None);

        rpcResults.ShouldHaveSingleItem().ShouldBeOfType<TChatInviteJoinResultOk>().Updates.ShouldBeOfType<TUpdates>();
    }

    // ------------------------------------------------------------------
    // 5. ComposeMessageWithAIHandler & GetStarGiftWithdrawalUrlHandler
    // ------------------------------------------------------------------

    [Fact]
    public async Task ComposeMessageWithAIHandler_maps_all_IInputAiComposeTone_variants()
    {
        var observedTones = new List<string?>();
        var aiService = new Mock<IAiTextService>();
        aiService.Setup(s => s.ComposeAsync(It.IsAny<ITextWithEntities>(), It.IsAny<AiEdit>(), It.IsAny<CancellationToken>()))
            .Callback<ITextWithEntities, AiEdit, CancellationToken>((_, edit, _) => observedTones.Add(edit.Tone ?? edit.SingleUsePrompt))
            .ReturnsAsync(new TComposedMessageWithAI
            {
                ResultText = new TTextWithEntities { Text = "Hello!", Entities = [] }
            });

        var savedTones = new Mock<IAiComposeTones>();
        savedTones.Setup(s => s.PromptAsync(It.IsAny<IRequestInput>(), It.IsAny<TInputAiComposeToneSlug>())).ReturnsAsync("write like a pirate");
        savedTones.Setup(s => s.PromptAsync(It.IsAny<IRequestInput>(), It.IsAny<TInputAiComposeToneID>())).ReturnsAsync("keep it brief");
        var quota = new Mock<IAiEditorQuota>();
        quota.Setup(x => x.RunAsync(It.IsAny<IRequestInput>(), It.IsAny<Func<Task<IComposedMessageWithAI>>>()))
            .Returns((IRequestInput _, Func<Task<IComposedMessageWithAI>> compose) => compose());
        using var config = new MyTelegram.Messenger.Services.Impl.AppConfigHelper();
        var handler = new ComposeMessageWithAIHandler(aiService.Object, savedTones.Object, config, quota.Object);
        var text = new TTextWithEntities { Text = "hello", Entities = [] };

        IInputAiComposeTone?[] tones =
        [
            new TInputAiComposeToneDefault { Tone = "formal" },
            new TInputAiComposeToneSlug { Slug = "pirate_style" },
            new TInputAiComposeToneSingleUse { CustomPrompt = "sound enthusiastic" },
            new TInputAiComposeToneID { Id = 4242L, AccessHash = 999L },
            null
        ];

        foreach (var tone in tones)
        {
            await handler.HandleAsync(CreateInput(UserId), new RequestComposeMessageWithAI
            {
                Text = text,
                Proofread = tone == null,
                Tone = tone
            });
        }

        observedTones.ShouldBe(["formal", "write like a pirate", "sound enthusiastic", "keep it brief", null]);
    }

    [Fact]
    public async Task GetStarGiftWithdrawalUrlHandler_validates_TmpPassword_and_session_before_issuing_a_link()
    {
        var uniqueGift = new SavedStarGiftDocument { OwnerUserId = UserId, IsUnique = true, UniqueSlug = "TestGift-1" };
        var regularGift = new SavedStarGiftDocument { OwnerUserId = UserId, IsUnique = false };
        var owner = new StarGiftOwner(UserId, 0, CanManage: true);

        var access = new Mock<IStarGiftAccessService>();
        access.Setup(a => a.ResolveSavedAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputSavedStarGift>()))
            .ReturnsAsync((uniqueGift, owner));

        var twoFactor = new Mock<ITwoFactorService>();
        var freshness = new Mock<MyTelegram.Messenger.Services.Auth.ISessionFreshnessChecker>();
        var chain = new Mock<IGiftChainService>();
        chain.Setup(c => c.Withdraw(It.IsAny<IRequestInput>(), uniqueGift, false, true))
            .ReturnsAsync("https://testgramnft.xie.su/withdraw#token");
        var handler = new GetStarGiftWithdrawalUrlHandler(access.Object, twoFactor.Object, freshness.Object, chain.Object);
        var giftRef = new TInputSavedStarGiftUser { MsgId = 10 };

        // Non-unique gift -> 400 STARGIFT_NOT_UNIQUE
        access.Setup(a => a.ResolveSavedAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputSavedStarGift>()))
            .ReturnsAsync((regularGift, owner));
        var nonUniqueEx = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(CreateInput(UserId), new RequestGetStarGiftWithdrawalUrl
            {
                Stargift = giftRef,
                TmpPassword = new byte[] { 1, 2, 3 }
            }));
        nonUniqueEx.RpcError.ErrorCode.ShouldBe(400);
        nonUniqueEx.RpcError.Message.ShouldBe("STARGIFT_NOT_UNIQUE");

        access.Setup(a => a.ResolveSavedAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputSavedStarGift>()))
            .ReturnsAsync((uniqueGift, owner));

        // Missing 2FA password -> 400 PASSWORD_MISSING
        twoFactor.Setup(t => t.GetPasswordAsync(UserId)).ReturnsAsync((UserPasswordDocument?)null);
        var no2FaEx = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(CreateInput(UserId), new RequestGetStarGiftWithdrawalUrl
            {
                Stargift = giftRef,
                TmpPassword = new byte[] { 1, 2, 3 }
            }));
        no2FaEx.RpcError.ErrorCode.ShouldBe(400);
        no2FaEx.RpcError.Message.ShouldBe("PASSWORD_MISSING");

        // User has 2FA configured
        twoFactor.Setup(t => t.GetPasswordAsync(UserId))
            .ReturnsAsync(new UserPasswordDocument { PasswordHash = [1, 2, 3] });

        // Empty TmpPassword -> 400 PASSWORD_HASH_INVALID (without calling ValidateTmpPasswordAsync)
        var emptyTmpEx = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(CreateInput(UserId), new RequestGetStarGiftWithdrawalUrl
            {
                Stargift = giftRef,
                TmpPassword = ReadOnlyMemory<byte>.Empty
            }));
        emptyTmpEx.RpcError.ErrorCode.ShouldBe(400);
        emptyTmpEx.RpcError.Message.ShouldBe("PASSWORD_HASH_INVALID");
        twoFactor.Verify(t => t.ValidateTmpPasswordAsync(It.IsAny<long>(), It.IsAny<ReadOnlyMemory<byte>>()), Times.Never);

        // Invalid TmpPassword -> 400 PASSWORD_HASH_INVALID
        var badToken = new byte[] { 9, 8, 7 };
        var goodToken = new byte[] { 1, 2, 3, 4 };
        twoFactor.Setup(t => t.ValidateTmpPasswordAsync(UserId, It.IsAny<ReadOnlyMemory<byte>>()))
            .ReturnsAsync((long _, ReadOnlyMemory<byte> m) => m.Span.SequenceEqual(goodToken));

        var invalidTmpEx = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(CreateInput(UserId), new RequestGetStarGiftWithdrawalUrl
            {
                Stargift = giftRef,
                TmpPassword = badToken
            }));
        invalidTmpEx.RpcError.ErrorCode.ShouldBe(400);
        invalidTmpEx.RpcError.Message.ShouldBe("PASSWORD_HASH_INVALID");

        chain.Verify(x => x.Withdraw(It.IsAny<IRequestInput>(), It.IsAny<SavedStarGiftDocument>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        var result = await handler.HandleAsync(CreateInput(UserId), new RequestGetStarGiftWithdrawalUrl
        {
            Stargift = giftRef,
            TmpPassword = goodToken
        });
        result.ShouldBeOfType<TRpcResult>().Result.ShouldBeOfType<TStarGiftWithdrawalUrl>()
            .Url.ShouldBe("https://testgramnft.xie.su/withdraw#token");
        freshness.Verify(f => f.EnsureMatureAsync(It.IsAny<IRequestInput>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // ------------------------------------------------------------------
    // 6. TVector<int> single-element constructor vs WithCapacity
    // ------------------------------------------------------------------

    [Fact]
    public void TVector_single_int_argument_creates_single_element_vector_and_WithCapacity_creates_empty_vector()
    {
        var single = new TVector<int>(42);
        single.Count.ShouldBe(1);
        single[0].ShouldBe(42);

        var emptyWithCapacity = TVector<int>.WithCapacity(42);
        emptyWithCapacity.Count.ShouldBe(0);
    }

    // ------------------------------------------------------------------
    // 7. LegacyReplyMarkupBsonSerializer (MongoDB MessageReadModel.ReplyMarkup2)
    // ------------------------------------------------------------------

    [Fact]
    public void LegacyReplyMarkupBsonSerializer_reads_legacy_MessageReadModel_inline_and_keyboard_markups_and_roundtrips()
    {
        new ServiceCollection().RegisterMongoDbSerializer();

        // Legacy Layer <= 224 inline markup with deleted TKeyboardButtonCallback/Url/Buy/UrlAuth
        // inside TKeyboardButtonRow (which became TKeyboardInlineButtonRow + TKeyboardInlineButton in L235+).
        var legacyInlineDoc = new BsonDocument
        {
            ["_id"] = "message-legacy-inline-1",
            ["OwnerPeerId"] = UserId,
            ["MessageId"] = 101,
            ["Date"] = 1775000000,
            ["Message"] = "Choose an action",
            ["ReplyMarkup2"] = new BsonDocument
            {
                ["_t"] = "TReplyInlineMarkup",
                ["Rows"] = new BsonArray
                {
                    new BsonDocument
                    {
                        ["_t"] = "TKeyboardButtonRow",
                        ["Buttons"] = new BsonArray
                        {
                            new BsonDocument
                            {
                                ["_t"] = "TKeyboardButtonCallback",
                                ["RequiresPassword"] = true,
                                ["Style"] = new BsonDocument { ["_t"] = "TKeyboardButtonStyle", ["BgPrimary"] = true, ["Icon"] = 5368324170671202286L },
                                ["Text"] = "Approve",
                                ["Data"] = "bot_select:cand_bot"
                            },
                            new BsonDocument
                            {
                                ["_t"] = "TKeyboardButtonUrl",
                                ["Text"] = "Website",
                                ["Url"] = "https://example.org"
                            },
                            new BsonDocument
                            {
                                ["_t"] = "TKeyboardButtonBuy",
                                ["Text"] = "Pay"
                            },
                            new BsonDocument
                            {
                                ["_t"] = "TKeyboardButtonUrlAuth",
                                ["Text"] = "Auth",
                                ["FwdText"] = "Fwd",
                                ["Url"] = "https://auth.example.org",
                                ["ButtonId"] = 12
                            }
                        }
                    }
                }
            }
        };

        var inlineRm = BsonSerializer.Deserialize<MessageReadModel>(legacyInlineDoc);
        var inlineMarkup = inlineRm.ReplyMarkup2.ShouldBeOfType<TReplyInlineMarkup>();
        inlineMarkup.Rows.Count.ShouldBe(1);
        var inlineBtns = inlineMarkup.Rows[0].ShouldBeOfType<TKeyboardInlineButtonRow>().Buttons;
        inlineBtns.Count.ShouldBe(4);

        var cbBtn = inlineBtns[0].ShouldBeOfType<TKeyboardInlineButton>();
        cbBtn.Text.ShouldBe("Approve");
        cbBtn.Style.ShouldBeOfType<TKeyboardButtonStyle>().BgPrimary.ShouldBeTrue();
        var cbType = cbBtn.Type.ShouldBeOfType<TInlineButtonTypeCallback>();
        cbType.RequiresPassword.ShouldBeTrue();
        Encoding.UTF8.GetString(cbType.Data.Span).ShouldBe("bot_select:cand_bot");

        inlineBtns[1].ShouldBeOfType<TKeyboardInlineButton>().Type.ShouldBeOfType<TInlineButtonTypeUrl>().Url.ShouldBe("https://example.org");
        inlineBtns[2].ShouldBeOfType<TKeyboardInlineButton>().Type.ShouldBeOfType<TInlineButtonTypeBuy>();
        inlineBtns[3].ShouldBeOfType<TKeyboardInlineButton>().Type.ShouldBeOfType<TInlineButtonTypeUrlAuth>().ButtonId.ShouldBe(12);

        // Native Layer 237 TL wire bytes + BSON round-trip must be lossless.
        var expectedInlineWire = inlineMarkup.ToBytes();
        var roundTrippedInlineBson = inlineRm.ToBsonDocument();
        var roundTrippedInline = BsonSerializer.Deserialize<MessageReadModel>(roundTrippedInlineBson);
        roundTrippedInline.ReplyMarkup2!.ToBytes().ShouldBe(expectedInlineWire);

        // Legacy Layer <= 224 reply keyboard markup with TKeyboardButton missing Type + TKeyboardButtonRequestPeer.
        var legacyKbDoc = new BsonDocument
        {
            ["_id"] = "message-legacy-kb-2",
            ["OwnerPeerId"] = UserId,
            ["MessageId"] = 102,
            ["Date"] = 1775000001,
            ["Message"] = "Pick a peer",
            ["ReplyMarkup2"] = new BsonDocument
            {
                ["_t"] = "TReplyKeyboardMarkup",
                ["Resize"] = true,
                ["Rows"] = new BsonArray
                {
                    new BsonDocument
                    {
                        ["_t"] = "TKeyboardButtonRow",
                        ["Buttons"] = new BsonArray
                        {
                            new BsonDocument { ["_t"] = "TKeyboardButton", ["Text"] = "Simple" },
                            new BsonDocument
                            {
                                ["_t"] = "TKeyboardButtonRequestPeer",
                                ["Text"] = "Select Bot",
                                ["ButtonId"] = 5,
                                ["MaxQuantity"] = 1,
                                ["PeerType"] = new BsonDocument { ["_t"] = "TRequestPeerTypeUser", ["Bot"] = true }
                            }
                        }
                    }
                }
            }
        };

        var kbRm = BsonSerializer.Deserialize<MessageReadModel>(legacyKbDoc);
        var kbMarkup = kbRm.ReplyMarkup2.ShouldBeOfType<TReplyKeyboardMarkup>();
        var kbBtns = kbMarkup.Rows[0].ShouldBeOfType<TKeyboardButtonRow>().Buttons;
        kbBtns.Count.ShouldBe(2);
        kbBtns[0].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TButtonTypeDefault>();
        var reqPeer = kbBtns[1].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TButtonTypeRequestPeer>();
        reqPeer.ButtonId.ShouldBe(5);
        reqPeer.PeerType.ShouldBeOfType<TRequestPeerTypeUser>().Bot.ShouldBe(true);

        var expectedKbWire = kbMarkup.ToBytes();
        var roundTrippedKb = BsonSerializer.Deserialize<MessageReadModel>(kbRm.ToBsonDocument());
        roundTrippedKb.ReplyMarkup2!.ToBytes().ShouldBe(expectedKbWire);
    }

    // ------------------------------------------------------------------
    // 8. EventFlow SystemTextJsonSerializer + MyMessengerJsonContext (Debug & Release NativeAOT)
    // ------------------------------------------------------------------

    [Fact]
    public void EventFlow_SystemTextJsonSerializer_with_MyMessengerJsonContext_reads_legacy_OutboxMessageCreatedEvent_and_PaidMessageAction()
    {
        var services = new ServiceCollection();
        services.AddSystemTextJson(options =>
        {
            options.TypeInfoResolverChain.Add(MyMessengerJsonContext.Default);
        });
        using var sp = services.BuildServiceProvider();
        var jsonSerializer = sp.GetRequiredService<IJsonSerializer>();

        // Realistic persisted Layer <= 224 EventFlow JSON event containing both a legacy
        // TReplyInlineMarkup (TKeyboardButtonRow + TKeyboardButtonCallback string Data)
        // and the preserved TMessageActionPaidMessage.
        const string legacyEventJson = """
        {
          "OutboxMessageItem": {
            "OwnerPeer": { "PeerType": 2, "PeerId": 2370001 },
            "ToPeer": { "PeerType": 2, "PeerId": 2370099 },
            "SenderPeer": { "PeerType": 2, "PeerId": 2370001 },
            "SenderUserId": 2370001,
            "MessageId": 42,
            "Message": "Legacy inline bot reply",
            "Date": 1775000000,
            "RandomId": 123456789,
            "IsOut": true,
            "SendMessageType": 0,
            "MessageType": 0,
            "MessageSubType": 0,
            "ReplyMarkup": {
              "$type": "TReplyInlineMarkup",
              "Rows": [
                {
                  "$type": "TKeyboardButtonRow",
                  "Buttons": [
                    {
                      "$type": "TKeyboardButtonCallback",
                      "Text": "Select",
                      "Data": "bot_select:cand_bot"
                    },
                    {
                      "$type": "TKeyboardButtonUrl",
                      "Text": "Open",
                      "Url": "https://example.org"
                    }
                  ]
                }
              ]
            },
            "MessageAction": {
              "$type": "TMessageActionPaidMessage",
              "Stars": 50
            }
          }
        }
        """;

        var ev = jsonSerializer.Deserialize<OutboxMessageCreatedEvent>(legacyEventJson);
        ev.ShouldNotBeNull();
        var inline = ev.OutboxMessageItem.ReplyMarkup.ShouldBeOfType<TReplyInlineMarkup>();
        var btns = inline.Rows[0].ShouldBeOfType<TKeyboardInlineButtonRow>().Buttons;
        btns.Count.ShouldBe(2);
        var cb = btns[0].ShouldBeOfType<TKeyboardInlineButton>().Type.ShouldBeOfType<TInlineButtonTypeCallback>();
        Encoding.UTF8.GetString(cb.Data.Span).ShouldBe("bot_select:cand_bot");
        btns[1].ShouldBeOfType<TKeyboardInlineButton>().Type.ShouldBeOfType<TInlineButtonTypeUrl>().Url.ShouldBe("https://example.org");

        var paidAction = ev.OutboxMessageItem.MessageAction.ShouldBeOfType<TMessageActionPaidMessage>();
        paidAction.Stars.ShouldBe(50);

        // Must serialize cleanly back to JSON (native Layer 237) and deserialize with identical TL bytes.
        var wireBefore = inline.ToBytes();
        var reSerialized = jsonSerializer.Serialize(ev);
        reSerialized.ShouldContain("TKeyboardInlineButtonRow");
        reSerialized.ShouldContain("TInlineButtonTypeCallback");
        var reDeserialized = jsonSerializer.Deserialize<OutboxMessageCreatedEvent>(reSerialized);
        reDeserialized.ShouldNotBeNull();
        reDeserialized.OutboxMessageItem.ReplyMarkup!.ToBytes().ShouldBe(wireBefore);
    }

    // ------------------------------------------------------------------
    // 9. Real MongoDB + EventFlow PtsForAuthKeyIdReadModel restart & monotonic persistence
    // ------------------------------------------------------------------

    [RequiresMongoDbFact]
    public async Task PtsForAuthKeyIdReadModel_persists_advancement_after_restart_when_Mongo_version_exceeds_aggregate_seq()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        var dbName = db.DatabaseNamespace.DatabaseName;

        var ptsId = PtsId.Create(UserId, PermAuthKeyId);
        var col = db.GetCollection<BsonDocument>("eventflow-ptsforauthkeyidreadmodel");

        // Pre-seed a realistic pre-restart document with Version = 623 and 0 EventFlow snapshots,
        // matching live production state where PtsAggregate implements ISkipAggregateEvents.
        await col.InsertOneAsync(new BsonDocument
        {
            ["_id"] = ptsId.Value,
            ["GlobalSeqNo"] = 5580350L,
            ["PeerId"] = UserId,
            ["PermAuthKeyId"] = PermAuthKeyId,
            ["Pts"] = 1089,
            ["Qts"] = 0,
            ["Version"] = 623L
        });

        ServiceProvider BuildFreshNode()
        {
            var sc = new ServiceCollection();
            sc.AddLogging();
            sc.AddSingleton(mongo.Client);
            sc.AddSingleton(db);
            sc.AddSingleton<IMongoDbContext>(new InlineMongoDbContext(mongo.Client, db));
            sc.AddSingleton<IMongoDbEventSequenceStore, MongoDbEventSequenceStore>();
            sc.AddEventFlow(ef =>
            {
                ef.AddDefaults(typeof(MyTelegram.Domain.Specs).Assembly);
                ef.ConfigureMongoDb(mongo.Client, dbName);
                ef.UseMongoDbEventStore();
                ef.UseMongoDbSnapshotStore();
                ef.UseMongoDbReadModel<PtsAggregate, PtsId, PtsForAuthKeyIdReadModel>();
            });
            return sc.BuildServiceProvider();
        }

        // First restart: fresh aggregate starts at Version 0 -> emits seq 1, while MongoDB has Version 623.
        // MySingleAggregateReadStoreManager must rebase expectedVersion instead of silently dropping the update,
        // and PtsForAuthKeyIdReadModel must advance GlobalSeqNo while preserving existing Pts=1089 (since incoming pts=0).
        using (var sp1 = BuildFreshNode())
        {
            var cmdBus = sp1.GetRequiredService<ICommandBus>();
            await cmdBus.PublishAsync(
                new UpdatePtsForAuthKeyIdCommand(ptsId, UserId, PermAuthKeyId, pts: 0, changedUnreadCount: 0, globalSeqNo: 5580400L),
                CancellationToken.None);
        }

        var afterAdvance = await col.Find(Builders<BsonDocument>.Filter.Eq("_id", ptsId.Value)).FirstAsync();
        afterAdvance["GlobalSeqNo"].AsInt64.ShouldBe(5580400L);
        afterAdvance["Pts"].AsInt32.ShouldBe(1089);
        afterAdvance["Version"].AsInt64.ShouldBe(624L);

        // Second restart: a stale command with smaller Pts (500 < 1089) and GlobalSeqNo (100 < 5580400)
        // must NOT regress the persisted monotonic cursor.
        using (var sp2 = BuildFreshNode())
        {
            var cmdBus = sp2.GetRequiredService<ICommandBus>();
            await cmdBus.PublishAsync(
                new UpdatePtsForAuthKeyIdCommand(ptsId, UserId, PermAuthKeyId, pts: 500, changedUnreadCount: 0, globalSeqNo: 100L),
                CancellationToken.None);
        }

        var afterStale = await col.Find(Builders<BsonDocument>.Filter.Eq("_id", ptsId.Value)).FirstAsync();
        afterStale["GlobalSeqNo"].AsInt64.ShouldBe(5580400L);
        afterStale["Pts"].AsInt32.ShouldBe(1089);
    }

    private sealed class InlineMongoDbContext(IMongoClient client, IMongoDatabase db) : IMongoDbContext
    {
        public IMongoClient GetClient() => client;
        public IMongoDatabase GetDatabase() => db;
        public string GetDatabaseName() => db.DatabaseNamespace.DatabaseName;
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static T Unwrap<T>(IObject? obj) where T : class =>
        (obj is TRpcResult rpc ? rpc.Result : obj).ShouldBeOfType<T>();

    private static IRequestInput CreateInput(long userId, long takeoutId = 0)
    {
        var mock = new Mock<IRequestInput>(MockBehavior.Loose);
        mock.SetupGet(x => x.UserId).Returns(userId);
        mock.SetupGet(x => x.AuthKeyId).Returns(PermAuthKeyId);
        mock.SetupGet(x => x.PermAuthKeyId).Returns(PermAuthKeyId);
        mock.SetupGet(x => x.Layer).Returns(Layers.LayerLatest);
        mock.SetupGet(x => x.ReqMsgId).Returns(777L);
        mock.SetupGet(x => x.TakeoutId).Returns(takeoutId);
        return mock.Object;
    }

    private static IMongoDatabase CreateMockMongo()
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

    private static GetDifferenceHandler CreateGetDifferenceHandler(IQueryProcessor queryProcessor, ICommandBus commandBus)
    {
        return new GetDifferenceHandler(
            new NoBotQtsCounter(),
            new StubMessageAppService(),
            new StubPtsHelper(),
            queryProcessor,
            new RecordingAckCacheService(),
            new RecordingDifferenceConverterService(),
            new InMemorySecretChatMessageStore(),
            channelAppService: null,
            commandBus: commandBus);
    }

    private sealed class DifferenceAdvanceQueryProcessor(
        long authKeyGlobalSeqNo,
        int authKeyPts,
        List<IUpdatesReadModel> channelUpdates) : IQueryProcessor
    {
        public Task<TResult> ProcessAsync<TResult>(IQuery<TResult> query, CancellationToken cancellationToken)
        {
            object result = query switch
            {
                GetPtsByPeerIdQuery => new SimplePtsReadModel { PeerId = UserId, Pts = authKeyPts, GlobalSeqNo = authKeyGlobalSeqNo },
                GetPtsByPermAuthKeyIdQuery => new SimplePtsForAuthKeyIdReadModel
                {
                    PeerId = UserId,
                    PermAuthKeyId = PermAuthKeyId,
                    Pts = authKeyPts,
                    GlobalSeqNo = authKeyGlobalSeqNo
                },
                GetChannelIdListByMemberUserIdQuery => (IReadOnlyCollection<long>)[ChannelId],
                GetUpdatesByGlobalSeqNoQuery => (IReadOnlyCollection<IUpdatesReadModel>)[],
                GetUpdatesQuery => (IReadOnlyCollection<IUpdatesReadModel>)[],
                GetChannelUpdatesByGlobalSeqNoQuery => (IReadOnlyCollection<IUpdatesReadModel>)channelUpdates,
                _ => throw new NotSupportedException($"Unexpected query type {query.GetType().Name}")
            };

            return Task.FromResult((TResult)result);
        }
    }

    private sealed class SimplePtsReadModel : IPtsReadModel
    {
        public int Date { get; init; }
        public long GlobalSeqNo { get; init; }
        public string Id { get; init; } = "pts-l237";
        public long PeerId { get; init; }
        public int Pts { get; init; }
        public int Qts { get; init; }
        public int Seq { get; init; } = 1;
        public int UnreadCount { get; init; }
        public int MaxMessageId { get; init; }
    }

    private sealed class SimplePtsForAuthKeyIdReadModel : IPtsForAuthKeyIdReadModel
    {
        public string Id { get; init; } = "pts-authkey-l237";
        public long PeerId { get; init; }
        public long PermAuthKeyId { get; init; }
        public int Pts { get; init; }
        public int Qts { get; init; }
        public long GlobalSeqNo { get; init; }
    }
}
