using System.Buffers;
using EventFlow;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Channel;
using MyTelegram.Domain.Shared;
using MyTelegram.EventBus;
using MyTelegram.Messenger;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Premium;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Premium;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Boosts;

/// <summary>
/// Unit and MongoDB integration tests covering the core Telegram Boost API:
/// <c>premium.getMyBoosts</c>, <c>premium.applyBoost</c>, <c>premium.getBoostsStatus</c>,
/// <c>premium.getBoostsList</c>, <c>premium.getUserBoosts</c>, <see cref="BoostService"/>,
/// <see cref="BoostAnnouncementService"/>, <see cref="BoostDocumentReader"/>, and
/// <c>updateBotChatBoost</c>.
/// See https://corefork.telegram.org/api/boost
/// </summary>
public class BoostServiceAndHandlersTests
{
    private const long UserA = 5_000_001;
    private const long UserB = 5_000_002;
    private const long BotAdminId = 5_900_001;
    private const long ChannelIdVal = 810_000_001;
    private const long ChannelIdVal2 = 810_000_002;
    private const long SupergroupIdVal = 810_000_003;

    private static T Unwrap<T>(IObject? result) => (T)(result is TRpcResult rpc ? rpc.Result : result!);

    private static IRequestInput RequestInput(long userId = UserA)
    {
        var mock = new Mock<IRequestInput>(MockBehavior.Loose);
        mock.SetupGet(x => x.UserId).Returns(userId);
        mock.SetupGet(x => x.AuthKeyId).Returns(1001);
        mock.SetupGet(x => x.PermAuthKeyId).Returns(1001);
        mock.SetupGet(x => x.AccessHashKeyId).Returns(1001);
        mock.SetupGet(x => x.Layer).Returns(222);
        mock.SetupGet(x => x.RequestId).Returns(Guid.NewGuid());
        return mock.Object;
    }

    private static IChannelReadModel MockChannel(
        long channelId,
        long creatorId = UserA,
        bool broadcast = true,
        bool isMonoforum = false,
        string? username = "boosttestchan",
        int participantsCount = 20,
        List<ChatAdmin>? admins = null,
        List<long>? bots = null)
    {
        var mock = new Mock<IChannelReadModel>(MockBehavior.Loose);
        mock.SetupGet(x => x.ChannelId).Returns(channelId);
        mock.SetupGet(x => x.CreatorId).Returns(creatorId);
        mock.SetupGet(x => x.Broadcast).Returns(broadcast);
        mock.SetupGet(x => x.MegaGroup).Returns(!broadcast);
        mock.SetupGet(x => x.IsMonoforum).Returns(isMonoforum);
        mock.SetupGet(x => x.UserName).Returns(username);
        mock.SetupGet(x => x.ParticipantsCount).Returns(participantsCount);
        mock.SetupGet(x => x.AdminList).Returns(admins ?? []);
        mock.SetupGet(x => x.Bots).Returns(bots ?? []);
        return mock.Object;
    }

    private static IUserReadModel MockUser(long userId, bool premium = true)
    {
        var mock = new Mock<IUserReadModel>(MockBehavior.Loose);
        mock.SetupGet(x => x.UserId).Returns(userId);
        mock.SetupGet(x => x.Premium).Returns(premium);
        mock.SetupGet(x => x.FirstName).Returns($"User{userId}");
        return mock.Object;
    }

    private static IOptionsMonitor<MyTelegramMessengerServerOptions> DefaultOptions(int cooldownSeconds = 86400)
    {
        var opts = new MyTelegramMessengerServerOptions
        {
            Boosts = new BoostConfig
            {
                CooldownSeconds = cooldownSeconds,
                ServiceMessageDelaySeconds = 10,
                DefaultSlotLifetimeDays = 365
            }
        };
        var monitor = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        monitor.SetupGet(x => x.CurrentValue).Returns(opts);
        return monitor.Object;
    }

    private static (BoostService Service, Mock<ICommandBus> CommandBus, List<(long BotId, IUpdate Update)> BotUpdates, ChannelBoostLevelCache Cache)
        CreateBoostService(
            IMongoDatabase db,
            IUserAppService? userAppService = null,
            IChannelAppService? channelAppService = null,
            int cooldownSeconds = 86400)
    {
        var appConfig = new AppConfigHelper();
        var calc = new BoostLevelCalculator(db, appConfig);
        var cache = new ChannelBoostLevelCache(db, calc, NullLogger<ChannelBoostLevelCache>.Instance);
        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var capturedBotUpdates = new List<(long BotId, IUpdate Update)>();
        var botSender = new Mock<IBotUpdatesSender>(MockBehavior.Loose);
        var qts = 1;
        botSender
            .Setup(x => x.PushUpdateToBotAsync(
                It.IsAny<long>(),
                It.IsAny<Func<int, IUpdate>>(),
                It.IsAny<IList<IUser>?>(),
                It.IsAny<IList<IChat>?>()))
            .Callback<long, Func<int, IUpdate>, IList<IUser>?, IList<IChat>?>((botId, factory, _, _) =>
                capturedBotUpdates.Add((botId, factory(qts++))))
            .Returns(Task.CompletedTask);
        botSender
            .Setup(x => x.PushUpdateToBotAsync(
                It.IsAny<long>(),
                It.IsAny<IUpdate>(),
                It.IsAny<IList<IUser>?>(),
                It.IsAny<IList<IChat>?>()))
            .Callback<long, IUpdate, IList<IUser>?, IList<IChat>?>((botId, upd, _, _) =>
                capturedBotUpdates.Add((botId, upd)))
            .Returns(Task.CompletedTask);

        var chatConverter = new Mock<IChatConverterService>(MockBehavior.Loose);
        chatConverter
            .Setup(x => x.GetChannelListAsync(
                It.IsAny<IRequestWithAccessHashKeyId>(),
                It.IsAny<List<long>>(),
                It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>?>()))
            .ReturnsAsync((IRequestWithAccessHashKeyId _, List<long> ids, IReadOnlyCollection<IChannelMemberReadModel>? _) =>
                ids.Select(id => (IChat)new TChannel { Id = id, Title = $"Ch{id}", Photo = new TChatPhotoEmpty() }).ToList());

        var botMember = new Mock<IChannelMemberReadModel>(MockBehavior.Loose);
        botMember.SetupGet(x => x.UserId).Returns(BotAdminId);
        botMember.SetupGet(x => x.IsBot).Returns(true);

        var queryProcessor = new Mock<IQueryProcessor>(MockBehavior.Loose);
        queryProcessor
            .Setup(x => x.ProcessAsync(It.IsAny<GetChannelMemberListByChannelIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        queryProcessor
            .Setup(x => x.ProcessAsync(It.IsAny<GetBotMembersByChannelIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([botMember.Object]);

        var service = new BoostService(
            db,
            userAppService ?? Mock.Of<IUserAppService>(),
            channelAppService ?? Mock.Of<IChannelAppService>(),
            commandBus.Object,
            queryProcessor.Object,
            calc,
            cache,
            chatConverter.Object,
            Mock.Of<IUserConverterService>(),
            botSender.Object,
            Mock.Of<IEventBus>(),
            DefaultOptions(cooldownSeconds),
            NullLogger<BoostService>.Instance);

        return (service, commandBus, capturedBotUpdates, cache);
    }

    [Fact]
    public void BoostDocumentReader_handles_legacy_ObjectId_and_DateTime_and_shared_TL_flag_invariants()
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var oid = ObjectId.GenerateNewId();
        var legacyGiveawayDoc = new BsonDocument
        {
            ["_id"] = oid,
            ["ChannelId"] = ChannelIdVal,
            ["UserId"] = 0L,
            ["Slot"] = 0,
            ["Date"] = DateTime.UtcNow.AddMinutes(-5),
            ["Expires"] = DateTime.UtcNow.AddDays(30),
            ["Multiplier"] = 4,
            ["Source"] = "giveaway",
            ["Giveaway"] = true,
            ["GiveawayMsgId"] = 0,
            ["Unclaimed"] = true,
            ["UsedGiftSlug"] = "secret-slug-123"
        };

        var parsed = BoostDocumentReader.Parse(legacyGiveawayDoc);
        parsed.Id.ShouldBe(oid.ToString());
        parsed.IsChannelGiftOrGiveaway.ShouldBeTrue();
        parsed.IsUserSlot.ShouldBeFalse();
        parsed.IsActive(now).ShouldBeTrue();

        // Shared flag bit 2: Giveaway = true MUST guarantee GiveawayMsgId != null, and serialize cleanly.
        var tlBoostForOther = parsed.ToTBoost(viewerUserId: UserB);
        tlBoostForOther.Giveaway.ShouldBeTrue();
        tlBoostForOther.GiveawayMsgId.ShouldNotBeNull();
        tlBoostForOther.GiveawayMsgId!.Value.ShouldBeGreaterThan(0);
        tlBoostForOther.Unclaimed.ShouldBeTrue();
        tlBoostForOther.UserId.ShouldBeNull();
        // Unclaimed gift slug is hidden from unrelated viewers
        tlBoostForOther.UsedGiftSlug.ShouldBeNull();

        var writer = new ArrayBufferWriter<byte>();
        Should.NotThrow(() => tlBoostForOther.Serialize(writer));

        // Free slot TMyBoost invariants: Date = 0, Peer = null, CooldownUntilDate = null, Expires > now
        var freeSlotDoc = new BsonDocument
        {
            ["_id"] = $"slot-{UserA}-1",
            ["UserId"] = UserA,
            ["Slot"] = 1,
            ["IsSlot"] = true,
            ["ChannelId"] = 0L,
            ["Date"] = 0,
            ["Expires"] = now + 86400,
            ["CooldownUntilDate"] = now + 3600
        };
        var freeMyBoost = BoostDocumentReader.Parse(freeSlotDoc).ToTMyBoost(now);
        freeMyBoost.Slot.ShouldBe(1);
        freeMyBoost.Peer.ShouldBeNull();
        freeMyBoost.Date.ShouldBe(0);
        freeMyBoost.CooldownUntilDate.ShouldBeNull();
        freeMyBoost.Expires.ShouldBeGreaterThan(now);
    }

    [RequiresMongoDbFact]
    public async Task GetMyBoosts_auto_provisions_four_one_based_slots_for_premium_and_none_for_non_premium()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var userApp = new Mock<IUserAppService>();
        userApp.Setup(x => x.GetAsync((long?)UserA)).ReturnsAsync(MockUser(UserA, premium: true));
        userApp.Setup(x => x.GetAsync((long?)UserB)).ReturnsAsync(MockUser(UserB, premium: false));

        var (boostService, _, _, _) = CreateBoostService(mongo.Database, userApp.Object);
        var handler = new GetMyBoostsHandler(boostService);

        var resA = Unwrap<TMyBoosts>(await handler.HandleAsync(RequestInput(UserA), new RequestGetMyBoosts()));
        resA.MyBoosts.Count.ShouldBe(4);
        var slots = resA.MyBoosts.OfType<TMyBoost>().OrderBy(s => s.Slot).ToList();
        slots.Select(s => s.Slot).ShouldBe([1, 2, 3, 4]);
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var s in slots)
        {
            s.Peer.ShouldBeNull();
            s.Date.ShouldBe(0);
            s.CooldownUntilDate.ShouldBeNull();
            s.Expires.ShouldBeGreaterThan(now);
        }

        var resB = Unwrap<TMyBoosts>(await handler.HandleAsync(RequestInput(UserB), new RequestGetMyBoosts()));
        resB.MyBoosts.Count.ShouldBe(0);
    }

    [RequiresMongoDbFact]
    public async Task ApplyBoost_enforces_errors_cooldown_reassignment_level_sync_and_bot_updates()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var userApp = new Mock<IUserAppService>();
        userApp.Setup(x => x.GetAsync((long?)UserA)).ReturnsAsync(MockUser(UserA, premium: true));
        userApp.Setup(x => x.GetAsync((long?)UserB)).ReturnsAsync(MockUser(UserB, premium: false));

        var botAdmin = new ChatAdmin(UserA, true, BotAdminId, ChatAdminRights.GetCreatorRights(), "");
        var ch1 = MockChannel(ChannelIdVal, creatorId: UserA, broadcast: true, admins: [botAdmin], bots: [BotAdminId]);
        var ch2 = MockChannel(ChannelIdVal2, creatorId: UserA, broadcast: true, admins: [botAdmin], bots: [BotAdminId]);
        var privateCh = MockChannel(810_000_099, creatorId: UserB, broadcast: true, username: null);
        var monoforum = MockChannel(810_000_098, creatorId: UserA, broadcast: false, isMonoforum: true);

        var chApp = new Mock<IChannelAppService>();
        chApp.Setup(x => x.GetAsync((long?)ChannelIdVal)).ReturnsAsync(ch1);
        chApp.Setup(x => x.GetAsync((long?)ChannelIdVal2)).ReturnsAsync(ch2);
        chApp.Setup(x => x.GetAsync((long?)privateCh.ChannelId)).ReturnsAsync(privateCh);
        chApp.Setup(x => x.GetAsync((long?)monoforum.ChannelId)).ReturnsAsync(monoforum);
        chApp.Setup(x => x.IsChannelMemberAsync(UserA, privateCh.ChannelId)).ReturnsAsync(false);

        var (boostService, commandBus, botUpdates, cache) = CreateBoostService(mongo.Database, userApp.Object, chApp.Object, cooldownSeconds: 3600);
        var announcement = new Mock<IBoostAnnouncementService>(MockBehavior.Loose);

        var handler = new ApplyBoostHandler(
            mongo.Database,
            new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            userApp.Object,
            chApp.Object,
            boostService,
            announcement.Object,
            DefaultOptions(cooldownSeconds: 3600),
            NullLogger<ApplyBoostHandler>.Instance);

        // 1. Non-premium user with 0 slots -> PREMIUM_ACCOUNT_REQUIRED
        var exPrem = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(RequestInput(UserB), new RequestApplyBoost
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelIdVal, AccessHash = 0 }
        }));
        exPrem.RpcError.Message.ShouldBe("PREMIUM_ACCOUNT_REQUIRED");

        // 2. User peer -> PEER_ID_INVALID
        var exPeer = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(RequestInput(UserA), new RequestApplyBoost
        {
            Peer = new TInputPeerUser { UserId = UserB, AccessHash = 0 }
        }));
        exPeer.RpcError.Message.ShouldBe("PEER_ID_INVALID");

        // 3. Monoforum -> PEER_ID_INVALID
        var exMono = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(RequestInput(UserA), new RequestApplyBoost
        {
            Peer = new TInputPeerChannel { ChannelId = monoforum.ChannelId, AccessHash = 0 }
        }));
        exMono.RpcError.Message.ShouldBe("PEER_ID_INVALID");

        // 4. Private channel not joined -> CHANNEL_PRIVATE
        var exPriv = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(RequestInput(UserA), new RequestApplyBoost
        {
            Peer = new TInputPeerChannel { ChannelId = privateCh.ChannelId, AccessHash = 0 }
        }));
        exPriv.RpcError.Message.ShouldBe("CHANNEL_PRIVATE");

        // 5. Empty explicit slots -> SLOTS_EMPTY
        var exEmpty = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(RequestInput(UserA), new RequestApplyBoost
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelIdVal, AccessHash = 0 },
            Slots = []
        }));
        exEmpty.RpcError.Message.ShouldBe("SLOTS_EMPTY");

        // 6. Apply slot 1 to ch1 -> succeeds, sets cooldown, updates level, notifies bot + announcement
        var applied = Unwrap<TMyBoosts>(await handler.HandleAsync(RequestInput(UserA), new RequestApplyBoost
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelIdVal, AccessHash = 0 },
            Slots = [1]
        }));
        var slot1 = applied.MyBoosts.OfType<TMyBoost>().Single(s => s.Slot == 1);
        slot1.Peer.ShouldBeOfType<TPeerChannel>().ChannelId.ShouldBe(ChannelIdVal);
        slot1.CooldownUntilDate.ShouldNotBeNull();
        cache.GetLevel(ChannelIdVal).ShouldBe(1);
        commandBus.Verify(x => x.PublishAsync(It.IsAny<UpdateBoostLevelCommand>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        botUpdates.ShouldContain(u => u.BotId == BotAdminId && u.Update is TUpdateBotChatBoost);
        announcement.Verify(x => x.EnqueueAsync(ChannelIdVal, UserA, 1, true, It.IsAny<CancellationToken>()), Times.Once);

        // 7. Re-applying same slot 1 to ch1 -> BOOST_NOT_MODIFIED
        var exSame = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(RequestInput(UserA), new RequestApplyBoost
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelIdVal, AccessHash = 0 },
            Slots = [1]
        }));
        exSame.RpcError.Message.ShouldBe("BOOST_NOT_MODIFIED");

        // 8. Moving slot 1 to ch2 during cooldown -> 420 FLOOD_WAIT_X
        var exWait = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(RequestInput(UserA), new RequestApplyBoost
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelIdVal2, AccessHash = 0 },
            Slots = [1]
        }));
        exWait.RpcError.ErrorCode.ShouldBe(420);
        exWait.RpcError.Message.ShouldStartWith("FLOOD_WAIT_");

        // 9. Expire cooldown in DB and move slot 1 to ch2 -> removes from ch1 (Expires=0 bot update), adds to ch2
        var col = mongo.Database.GetCollection<BsonDocument>(BoostSlotHelper.CollectionName);
        await col.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("UserId", UserA) & Builders<BsonDocument>.Filter.Eq("Slot", 1),
            Builders<BsonDocument>.Update.Set("CooldownUntilDate", 1));

        botUpdates.Clear();
        await handler.HandleAsync(RequestInput(UserA), new RequestApplyBoost
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelIdVal2, AccessHash = 0 },
            Slots = [1]
        });

        cache.GetLevel(ChannelIdVal).ShouldBe(0);
        cache.GetLevel(ChannelIdVal2).ShouldBe(1);
        botUpdates.Count(u => u.BotId == BotAdminId && u.Update is TUpdateBotChatBoost { Boost: TBoost { Expires: 0 } }).ShouldBe(1);
        botUpdates.Count(u => u.BotId == BotAdminId && u.Update is TUpdateBotChatBoost { Boost: TBoost { Expires: > 0 } }).ShouldBe(1);
    }

    [RequiresMongoDbFact]
    public async Task GetBoostsStatus_guest_requires_a_live_public_discussion_link()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var group = MockChannel(ChannelIdVal, broadcast: false, username: null);
        var source = MockChannel(ChannelIdVal2);
        Mock.Get(group).SetupGet(x => x.LinkedChatId).Returns(ChannelIdVal2);
        Mock.Get(source).SetupGet(x => x.LinkedChatId).Returns(ChannelIdVal);
        var channels = new Mock<IChannelAppService>();
        channels.Setup(x => x.GetAsync((long?)ChannelIdVal)).ReturnsAsync(group);
        channels.Setup(x => x.GetAsync((long?)ChannelIdVal2)).ReturnsAsync(source);
        var queries = new Mock<IQueryProcessor>();
        var handler = new GetBoostsStatusHandler(mongo.Database, new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(), channels.Object,
            new BoostLevelCalculator(mongo.Database, new AppConfigHelper()), queries.Object);
        var request = new RequestGetBoostsStatus { Peer = new TInputPeerChannel { ChannelId = ChannelIdVal } };

        var status = Unwrap<TBoostsStatus>(await handler.HandleAsync(RequestInput(UserB), request));
        status.GiftBoosts.ShouldBeNull();
        status.PremiumAudience.ShouldBeNull();

        async Task ExpectPrivate()
        {
            var error = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(RequestInput(UserB), request));
            error.RpcError.Message.ShouldBe("CHANNEL_PRIVATE");
        }

        Mock.Get(source).SetupGet(x => x.LinkedChatId).Returns((long?)null);
        await ExpectPrivate();
        Mock.Get(source).SetupGet(x => x.LinkedChatId).Returns(ChannelIdVal);
        Mock.Get(source).SetupGet(x => x.UserName).Returns((string?)null);
        await ExpectPrivate();
        Mock.Get(source).SetupGet(x => x.UserName).Returns("publicchannel");
        queries.Setup(x => x.ProcessAsync(new GetChannelMemberByUserIdQuery(ChannelIdVal, UserB), default))
            .ReturnsAsync(Mock.Of<IChannelMemberReadModel>(x => x.Kicked));
        await ExpectPrivate();
    }

    [RequiresMongoDbFact]
    public async Task GetBoostsStatus_respects_admin_visibility_and_max_level_null_next_level()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var appConfig = new AppConfigHelper();
        var calc = new BoostLevelCalculator(mongo.Database, appConfig);

        // Seed 1 user boost + 1 giveaway boost (multiplier 4) + 1 prepaid giveaway
        var boostsCol = mongo.Database.GetCollection<BsonDocument>(BoostSlotHelper.CollectionName);
        await boostsCol.InsertManyAsync([
            new BsonDocument
            {
                ["_id"] = $"slot-{UserA}-1",
                ["UserId"] = UserA,
                ["ChannelId"] = ChannelIdVal,
                ["Slot"] = 1,
                ["IsSlot"] = true,
                ["Date"] = now - 10,
                ["Expires"] = now + 86400,
                ["Multiplier"] = 1
            },
            new BsonDocument
            {
                ["_id"] = "gw-1-boost-0",
                ["UserId"] = UserB,
                ["ChannelId"] = ChannelIdVal,
                ["Slot"] = 0,
                ["IsSlot"] = false,
                ["Date"] = now - 5,
                ["Expires"] = now + 86400,
                ["Multiplier"] = 4,
                ["Giveaway"] = true,
                ["GiveawayMsgId"] = 77
            }
        ]);

        await mongo.Database.GetCollection<BsonDocument>("giveaways").InsertOneAsync(new BsonDocument
        {
            ["_id"] = "prepaid-1",
            ["GiveawayId"] = 999L,
            ["ChannelId"] = ChannelIdVal,
            ["Status"] = "prepaid",
            ["Type"] = "stars",
            ["Winners"] = 5,
            ["Stars"] = 1000L,
            ["Boosts"] = 2,
            ["CreatedAt"] = now
        });

        var ch = MockChannel(ChannelIdVal, creatorId: UserA, broadcast: true, username: "myboostchan", participantsCount: 20);
        var chApp = new Mock<IChannelAppService>();
        chApp.Setup(x => x.GetAsync((long?)ChannelIdVal)).ReturnsAsync(ch);

        var handler = new GetBoostsStatusHandler(
            mongo.Database,
            new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            chApp.Object,
            calc,
            Mock.Of<IQueryProcessor>());

        // Non-admin viewer (UserB): admin-only fields MUST be null
        var nonAdminStatus = Unwrap<TBoostsStatus>(await handler.HandleAsync(RequestInput(UserB), new RequestGetBoostsStatus
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelIdVal, AccessHash = 0 }
        }));
        nonAdminStatus.Boosts.ShouldBe(5);
        nonAdminStatus.Level.ShouldBe(5);
        nonAdminStatus.CurrentLevelBoosts.ShouldBe(5);
        nonAdminStatus.NextLevelBoosts.ShouldBe(6);
        nonAdminStatus.BoostUrl.ShouldBe("https://t.me/boost/myboostchan");
        nonAdminStatus.GiftBoosts.ShouldBeNull();
        nonAdminStatus.PremiumAudience.ShouldBeNull();
        nonAdminStatus.PrepaidGiveaways.ShouldBeNull();
        nonAdminStatus.MyBoost.ShouldBeFalse();
        nonAdminStatus.MyBoostSlots.ShouldBeNull();

        // Admin viewer (UserA): admin-only fields populated + MyBoost/MyBoostSlots synced
        var adminStatus = Unwrap<TBoostsStatus>(await handler.HandleAsync(RequestInput(UserA), new RequestGetBoostsStatus
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelIdVal, AccessHash = 0 }
        }));
        adminStatus.GiftBoosts.ShouldBe(4);
        adminStatus.PrepaidGiveaways.ShouldNotBeNull();
        adminStatus.PrepaidGiveaways!.Count.ShouldBe(1);
        adminStatus.PrepaidGiveaways[0].ShouldBeOfType<TPrepaidStarsGiveaway>().Boosts.ShouldBe(2);
        adminStatus.MyBoost.ShouldBeTrue();
        adminStatus.MyBoostSlots.ShouldNotBeNull();
        adminStatus.MyBoostSlots!.ShouldContain(1);

        // Push channel past max level (100) -> NextLevelBoosts MUST be null
        await boostsCol.InsertOneAsync(new BsonDocument
        {
            ["_id"] = "gw-max",
            ["UserId"] = 0L,
            ["ChannelId"] = ChannelIdVal,
            ["Date"] = now,
            ["Expires"] = now + 86400,
            ["Multiplier"] = 120,
            ["Giveaway"] = true,
            ["GiveawayMsgId"] = 88,
            ["Unclaimed"] = true
        });

        var maxStatus = Unwrap<TBoostsStatus>(await handler.HandleAsync(RequestInput(UserA), new RequestGetBoostsStatus
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelIdVal, AccessHash = 0 }
        }));
        maxStatus.Level.ShouldBe(100);
        maxStatus.NextLevelBoosts.ShouldBeNull();
    }

    [RequiresMongoDbFact]
    public async Task GetBoostsList_and_GetUserBoosts_support_gifts_filter_multiplied_count_and_pagination()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var col = mongo.Database.GetCollection<BsonDocument>(BoostSlotHelper.CollectionName);

        await col.InsertManyAsync([
            new BsonDocument
            {
                ["_id"] = ObjectId.GenerateNewId(),
                ["UserId"] = UserA,
                ["ChannelId"] = ChannelIdVal,
                ["Slot"] = 1,
                ["IsSlot"] = true,
                ["Date"] = now - 30,
                ["Expires"] = now + 86400,
                ["Multiplier"] = 1
            },
            new BsonDocument
            {
                ["_id"] = "gw-list-1",
                ["UserId"] = UserB,
                ["ChannelId"] = ChannelIdVal,
                ["Slot"] = 0,
                ["IsSlot"] = false,
                ["Date"] = now - 20,
                ["Expires"] = now + 86400,
                ["Multiplier"] = 4,
                ["Giveaway"] = true,
                ["GiveawayMsgId"] = 42,
                ["UsedGiftSlug"] = "slug-abc"
            },
            new BsonDocument
            {
                ["_id"] = "expired-boost",
                ["UserId"] = UserA,
                ["ChannelId"] = ChannelIdVal,
                ["Slot"] = 2,
                ["IsSlot"] = true,
                ["Date"] = now - 1000,
                ["Expires"] = now - 10,
                ["Multiplier"] = 1
            }
        ]);

        var ch = MockChannel(ChannelIdVal, creatorId: UserA);
        var chApp = new Mock<IChannelAppService>();
        chApp.Setup(x => x.GetAsync((long?)ChannelIdVal)).ReturnsAsync(ch);

        var userApp = new Mock<IUserAppService>();
        userApp.Setup(x => x.GetAsync((long?)UserA)).ReturnsAsync(MockUser(UserA, premium: true));
        userApp.Setup(x => x.GetAsync((long?)UserB)).ReturnsAsync(MockUser(UserB, premium: true));
        userApp.Setup(x => x.GetListAsync(It.IsAny<IEnumerable<long>>()))
            .ReturnsAsync((IEnumerable<long> ids) => ids.Select(id => MockUser(id, premium: true)).ToList());

        var userConverter = new Mock<IUserConverterService>(MockBehavior.Loose);
        userConverter
            .Setup(x => x.ToUser(
                It.IsAny<IRequestWithAccessHashKeyId>(),
                It.IsAny<IUserReadModel>(),
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>?>(),
                It.IsAny<IContactReadModel?>(),
                It.IsAny<IContactReadModel?>(),
                It.IsAny<IReadOnlyCollection<IPrivacyReadModel>?>()))
            .Returns((IRequestWithAccessHashKeyId _, IUserReadModel u, IReadOnlyCollection<IPhotoReadModel>? _, IContactReadModel? _, IContactReadModel? _, IReadOnlyCollection<IPrivacyReadModel>? _) =>
                new TUser { Id = u.UserId, FirstName = $"U{u.UserId}" });

        var listHandler = new GetBoostsListHandler(
            mongo.Database,
            new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            chApp.Object,
            userApp.Object,
            userConverter.Object,
            Mock.Of<IChannelAdminRightsChecker>());

        // Page 1 (gifts=false, limit=1): Count = 1 + 4 = 5 (multiplied total!), 1 item returned, NextOffset present
        var page1 = Unwrap<TBoostsList>(await listHandler.HandleAsync(RequestInput(UserA), new RequestGetBoostsList
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelIdVal, AccessHash = 0 },
            Gifts = false,
            Offset = "",
            Limit = 1
        }));
        page1.Count.ShouldBe(5);
        page1.Boosts.Count.ShouldBe(1);
        page1.NextOffset.ShouldNotBeNullOrEmpty();

        // Page 2 using NextOffset -> returns second item and NextOffset == null
        var page2 = Unwrap<TBoostsList>(await listHandler.HandleAsync(RequestInput(UserA), new RequestGetBoostsList
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelIdVal, AccessHash = 0 },
            Gifts = false,
            Offset = page1.NextOffset!,
            Limit = 5
        }));
        page2.Count.ShouldBe(5);
        page2.Boosts.Count.ShouldBe(1);
        page2.NextOffset.ShouldBeNull();

        // Gifts = true -> ONLY giveaway boost (Count = 4)
        var giftsOnly = Unwrap<TBoostsList>(await listHandler.HandleAsync(RequestInput(UserA), new RequestGetBoostsList
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelIdVal, AccessHash = 0 },
            Gifts = true,
            Offset = "",
            Limit = 10
        }));
        giftsOnly.Count.ShouldBe(4);
        giftsOnly.Boosts.Count.ShouldBe(1);
        giftsOnly.Boosts[0].ShouldBeOfType<TBoost>().Giveaway.ShouldBeTrue();

        // GetUserBoosts for UserB -> returns UserB's giveaway boost
        var userBoostsHandler = new GetUserBoostsHandler(
            mongo.Database,
            new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            chApp.Object,
            userApp.Object,
            userConverter.Object,
            Mock.Of<IChannelAdminRightsChecker>());

        var ub = Unwrap<TBoostsList>(await userBoostsHandler.HandleAsync(RequestInput(UserA), new RequestGetUserBoosts
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelIdVal, AccessHash = 0 },
            UserId = new TInputUser { UserId = UserB, AccessHash = 0 }
        }));
        ub.Count.ShouldBe(4);
        ub.Boosts.Count.ShouldBe(1);
        ub.Users.Count.ShouldBe(1);
    }

    [RequiresMongoDbFact]
    public async Task BoostAnnouncementService_groups_supergroup_boosts_and_pushes_broadcast_only_to_booster()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var chApp = new Mock<IChannelAppService>();
        chApp.Setup(x => x.GetAsync((long?)SupergroupIdVal)).ReturnsAsync(MockChannel(SupergroupIdVal, broadcast: false));
        chApp.Setup(x => x.GetAsync((long?)ChannelIdVal)).ReturnsAsync(MockChannel(ChannelIdVal, broadcast: true));

        var sentMessages = new List<SendMessageInput>();
        var msgApp = new Mock<IMessageAppService>(MockBehavior.Loose);
        msgApp
            .Setup(x => x.SendMessageAsync(It.IsAny<List<SendMessageInput>>()))
            .Callback<List<SendMessageInput>>(list => sentMessages.AddRange(list))
            .Returns(Task.CompletedTask);

        var pushed = new List<(Peer Peer, IObject Data)>();
        var sender = new Mock<IObjectMessageSender>(MockBehavior.Loose);
        sender
            .Setup(x => x.PushMessageToPeerAsync(
                It.IsAny<Peer>(),
                It.IsAny<IUpdates>(),
                It.IsAny<long?>(),
                It.IsAny<long?>(),
                It.IsAny<long?>(),
                It.IsAny<long?>(),
                It.IsAny<int>(),
                It.IsAny<int?>(),
                It.IsAny<long>(),
                It.IsAny<PushData?>(),
                It.IsAny<List<long>?>()))
            .Callback<Peer, IUpdates, long?, long?, long?, long?, int, int?, long, PushData?, List<long>?>((peer, data, _, _, _, _, _, _, _, _, _) =>
                pushed.Add((peer, data)))
            .Returns(Task.CompletedTask);
        sender
            .Setup(x => x.PushMessageToPeerAsync(
                It.IsAny<Peer>(),
                It.IsAny<TUpdates>(),
                It.IsAny<long?>(),
                It.IsAny<long?>(),
                It.IsAny<long?>(),
                It.IsAny<long?>(),
                It.IsAny<int>(),
                It.IsAny<int?>(),
                It.IsAny<long>(),
                It.IsAny<PushData?>(),
                It.IsAny<List<long>?>()))
            .Callback<Peer, TUpdates, long?, long?, long?, long?, int, int?, long, PushData?, List<long>?>((peer, data, _, _, _, _, _, _, _, _, _) =>
                pushed.Add((peer, data)))
            .Returns(Task.CompletedTask);

        var idGen = new Mock<IIdGenerator>(MockBehavior.Loose);
        idGen.Setup(x => x.NextIdAsync(IdType.MessageId, It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(501);

        var userConverter = new Mock<IUserConverterService>(MockBehavior.Loose);
        userConverter
            .Setup(x => x.GetUserListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(), false, false))
            .ReturnsAsync([new TUser { Id = UserA, FirstName = "Booster" }]);
        var chatConverter = new Mock<IChatConverterService>(MockBehavior.Loose);
        chatConverter
            .Setup(x => x.GetChannelAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<long>(), true, null, false))
            .ReturnsAsync(new TChannel { Id = ChannelIdVal, Title = "Chan", Photo = new TChatPhotoEmpty() });

        var opts = new MyTelegramMessengerServerOptions
        {
            Boosts = new BoostConfig { ServiceMessageDelaySeconds = 10 }
        };
        var monitor = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        monitor.SetupGet(x => x.CurrentValue).Returns(opts);

        var sut = new BoostAnnouncementService(
            mongo.Database,
            msgApp.Object,
            chApp.Object,
            userConverter.Object,
            chatConverter.Object,
            sender.Object,
            idGen.Object,
            monitor.Object,
            NullLogger<BoostAnnouncementService>.Instance);

        // Two rapid boosts to supergroup -> grouped into single TMessageActionBoostApply { Boosts = 2 }
        await sut.EnqueueAsync(SupergroupIdVal, UserA, 1, broadcast: false);
        await sut.EnqueueAsync(SupergroupIdVal, UserA, 1, broadcast: false);

        // One boost to broadcast channel -> sent ONLY to booster via PushMessageToPeerAsync (pts_count=0)
        await sut.EnqueueAsync(ChannelIdVal, UserA, 1, broadcast: true);

        // Fast-forward FlushAt to simulate the grouping window elapsing
        await mongo.Database.GetCollection<BsonDocument>(BoostAnnouncementService.CollectionName)
            .UpdateManyAsync(Builders<BsonDocument>.Filter.Empty, Builders<BsonDocument>.Update.Set("FlushAt", 1));

        var flushed = await sut.FlushDueAsync();
        flushed.ShouldBe(2);

        sentMessages.Count.ShouldBe(1);
        sentMessages[0].ToPeer.PeerId.ShouldBe(SupergroupIdVal);
        sentMessages[0].SenderUserId.ShouldBe(UserA);
        sentMessages[0].MessageAction.ShouldBeOfType<TMessageActionBoostApply>().Boosts.ShouldBe(2);

        pushed.Count.ShouldBe(1);
        pushed[0].Peer.PeerType.ShouldBe(PeerType.User);
        pushed[0].Peer.PeerId.ShouldBe(UserA);
        var updates = pushed[0].Data.ShouldBeOfType<TUpdates>();
        var updNewChannelMsg = updates.Updates[0].ShouldBeOfType<TUpdateNewChannelMessage>();
        updNewChannelMsg.PtsCount.ShouldBe(0);
        var serviceMsg = updNewChannelMsg.Message.ShouldBeOfType<TMessageService>();
        serviceMsg.FromId.ShouldBeOfType<TPeerUser>().UserId.ShouldBe(UserA);
        serviceMsg.Action.ShouldBeOfType<TMessageActionBoostApply>().Boosts.ShouldBe(1);
    }

    [RequiresMongoDbFact]
    public async Task BoostService_lifecycle_handles_renewal_revocation_expiry_and_giveaway_claiming()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var botAdmin = new ChatAdmin(UserA, true, BotAdminId, ChatAdminRights.GetCreatorRights(), "");
        var ch = MockChannel(ChannelIdVal, creatorId: UserA, broadcast: true, admins: [botAdmin], bots: [BotAdminId]);
        var chApp = new Mock<IChannelAppService>();
        chApp.Setup(x => x.GetAsync((long?)ChannelIdVal)).ReturnsAsync(ch);

        var userApp = new Mock<IUserAppService>();
        userApp.Setup(x => x.GetAsync((long?)UserA)).ReturnsAsync(MockUser(UserA, premium: true));

        var (boostService, _, botUpdates, cache) = CreateBoostService(mongo.Database, userApp.Object, chApp.Object);

        // 1. Grant slots, assign slot 1, extend on renewal, then revoke on Premium expiry
        await boostService.EnsureSubscriptionSlotsAsync(UserA);
        var col = mongo.Database.GetCollection<BsonDocument>(BoostSlotHelper.CollectionName);
        await col.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("UserId", UserA) & Builders<BsonDocument>.Filter.Eq("Slot", 1),
            Builders<BsonDocument>.Update.Set("ChannelId", ChannelIdVal).Set("Date", now));

        var extendedTo = now + 720 * 86400;
        await boostService.ExtendSubscriptionSlotsAsync(UserA, extendedTo);
        var extendedDoc = await col.Find(Builders<BsonDocument>.Filter.Eq("UserId", UserA) & Builders<BsonDocument>.Filter.Eq("Slot", 1)).FirstAsync();
        BoostDocumentReader.GetInt32(extendedDoc, "Expires").ShouldBe(extendedTo);

        await boostService.RevokeSubscriptionSlotsAsync(UserA);
        (await boostService.GetUserActiveBoostCountAsync(ChannelIdVal, UserA)).ShouldBe(0);
        botUpdates.Any(u => u.BotId == BotAdminId && u.Update is TUpdateBotChatBoost { Boost: TBoost { Expires: 0 } }).ShouldBeTrue();

        // 2. Giveaway lifecycle: launch -> finalize -> claim gift code
        await boostService.RecordGiveawayBoostsAsync("gw-test-1", ChannelIdVal, 10, winnersCount: 1, multiplier: 4, expiresAt: now + 86400);
        cache.GetLevel(ChannelIdVal).ShouldBe(4);

        await boostService.FinalizeGiveawayBoostsAsync("gw-test-1", ChannelIdVal, 10,
            [(0L, "gift-slug-77", true)], multiplier: 4, expiresAt: now + 86400);

        await boostService.MarkGiftCodeBoostClaimedAsync("gift-slug-77", UserB);
        var claimedDoc = await col.Find(Builders<BsonDocument>.Filter.Eq("UsedGiftSlug", "gift-slug-77")).FirstAsync();
        BoostDocumentReader.GetBool(claimedDoc, "Unclaimed").ShouldBeFalse();
        BoostDocumentReader.GetInt64(claimedDoc, "UserId").ShouldBe(UserB);

        // 3. ProcessExpiredChannelBoostsAsync expires past boosts and notifies bot
        await col.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("UsedGiftSlug", "gift-slug-77"),
            Builders<BsonDocument>.Update.Set("Expires", now - 5));

        botUpdates.Clear();
        var processed = await boostService.ProcessExpiredChannelBoostsAsync();
        processed.ShouldBe(1);
        cache.GetLevel(ChannelIdVal).ShouldBe(0);
        botUpdates.Any(u => u.BotId == BotAdminId && u.Update is TUpdateBotChatBoost { Boost: TBoost { Expires: 0 } }).ShouldBeTrue();
    }
}
