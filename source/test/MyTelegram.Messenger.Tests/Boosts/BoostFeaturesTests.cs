using System.Reflection;
using EventFlow;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Converters.TLObjects.LatestLayer;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Channel;
using MyTelegram.Domain.Aggregates.Temp;
using MyTelegram.Domain.Shared;
using MyTelegram.EventBus;
using MyTelegram.Messenger;
using MyTelegram.Messenger.Handlers.LatestLayer.Channels;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Handlers.LatestLayer.Stories;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Business;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Entities;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.Scheduled;
using MyTelegram.Messenger.Services.Stats.Ingestion;
using MyTelegram.Messenger.Services.Stickers;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Messenger.Services.VideoProcessing;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Channels;
using MyTelegram.Schema.Messages;
using MyTelegram.Schema.Payments;
using MyTelegram.Schema.Stories;
using MyTelegram.Services.Extensions;
using MyTelegram.Services.Services;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Tests.Boosts;

/// <summary>
/// Tests for boost-dependent channel features and side bug fixes:
/// <c>channels.setBoostsToUnblockRestrictions</c>, slowmode + default-banned bypass vs personal bans,
/// <c>channels.setEmojiStickers</c>, <c>channels.restrictSponsoredMessages</c>, channel story quotas,
/// <c>message.from_boosts_applied</c>, <c>channel.level</c>, and <c>payments.launchPrepaidGiveaway</c>.
/// </summary>
public class BoostFeaturesTests
{
    private const long OwnerId = 6_000_001;
    private const long AdminId = 6_000_002;
    private const long MemberId = 6_000_003;
    private const long GroupId = 820_000_001;
    private const long BroadcastId = 820_000_002;

    private static T Unwrap<T>(IObject? result) => (T)(result is TRpcResult rpc ? rpc.Result : result!);

    private static IRequestInput RequestInput(long userId)
    {
        var mock = new Mock<IRequestInput>(MockBehavior.Loose);
        mock.SetupGet(x => x.UserId).Returns(userId);
        mock.SetupGet(x => x.AuthKeyId).Returns(2001);
        mock.SetupGet(x => x.PermAuthKeyId).Returns(2001);
        mock.SetupGet(x => x.AccessHashKeyId).Returns(2001);
        mock.SetupGet(x => x.Layer).Returns(222);
        mock.SetupGet(x => x.RequestId).Returns(Guid.NewGuid());
        return mock.Object;
    }

    private static IChannelReadModel MockChannel(
        long channelId,
        bool broadcast,
        int? level = null,
        int boostsToUnblock = 0,
        bool slowModeEnabled = false,
        ChatBannedRights? defaultBannedRights = null,
        List<ChatAdmin>? admins = null)
    {
        var mock = new Mock<IChannelReadModel>(MockBehavior.Loose);
        mock.SetupGet(x => x.ChannelId).Returns(channelId);
        mock.SetupGet(x => x.CreatorId).Returns(OwnerId);
        mock.SetupGet(x => x.Broadcast).Returns(broadcast);
        mock.SetupGet(x => x.MegaGroup).Returns(!broadcast);
        mock.SetupGet(x => x.IsMonoforum).Returns(false);
        mock.SetupGet(x => x.Level).Returns(level);
        mock.SetupGet(x => x.BoostsToUnblockRestrictions).Returns(boostsToUnblock);
        mock.SetupGet(x => x.SlowModeEnabled).Returns(slowModeEnabled);
        mock.SetupGet(x => x.DefaultBannedRights).Returns(defaultBannedRights);
        mock.SetupGet(x => x.AdminList).Returns(admins ?? []);
        mock.SetupGet(x => x.Title).Returns($"Chat{channelId}");
        return mock.Object;
    }

    [Fact]
    public void ChannelConverter_never_hardcodes_level_10_and_omits_level_zero()
    {
        var converterType = typeof(IChannelConverter).Assembly.GetType(
            "MyTelegram.Converters.TLObjects.LatestLayer.ChannelConverter", throwOnError: true)!;
        var converter = (IChannelConverter)Activator.CreateInstance(converterType, nonPublic: true)!;

        var unboosted = MockChannel(BroadcastId, broadcast: true, level: null);
        var zeroLevel = MockChannel(BroadcastId, broadcast: true, level: 0);
        var level5 = MockChannel(BroadcastId, broadcast: true, level: 5);

        ((TChannel)converter.ToChannel(unboosted)).Level.ShouldBeNull();
        ((TChannel)converter.ToChannel(zeroLevel)).Level.ShouldBeNull();
        ((TChannel)converter.ToChannel(level5)).Level.ShouldBe(5);
    }

    [Fact]
    public async Task SetBoostsToUnblockRestrictions_allows_ban_users_admin_validates_bounds_and_rejects_broadcast()
    {
        var group = MockChannel(GroupId, broadcast: false);
        var broadcast = MockChannel(BroadcastId, broadcast: true);

        var chApp = new Mock<IChannelAppService>();
        chApp.Setup(x => x.GetAsync((long?)GroupId)).ReturnsAsync(group);
        chApp.Setup(x => x.GetAsync((long?)BroadcastId)).ReturnsAsync(broadcast);

        var adminChecker = new Mock<IChannelAdminRightsChecker>(MockBehavior.Loose);
        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);

        var handler = new SetBoostsToUnblockRestrictionsHandler(
            Mock.Of<IAccessHashHelper2>(),
            chApp.Object,
            adminChecker.Object,
            commandBus.Object,
            Mock.Of<IEventBus>());

        // Broadcast channel rejected
        var exBroadcast = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(RequestInput(OwnerId),
            new RequestSetBoostsToUnblockRestrictions
            {
                Channel = new TInputChannel { ChannelId = BroadcastId, AccessHash = 0 },
                Boosts = 2
            }));
        exBroadcast.RpcError.Message.ShouldBe("CHANNEL_INVALID");

        // Out of bounds (> 8 or < 0) rejected
        var exHigh = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(RequestInput(AdminId),
            new RequestSetBoostsToUnblockRestrictions
            {
                Channel = new TInputChannel { ChannelId = GroupId, AccessHash = 0 },
                Boosts = 9
            }));
        exHigh.RpcError.Message.ShouldBe("BOOSTS_INVALID");

        // Non-owner admin with BanUsers succeeds and publishes command
        await handler.HandleAsync(RequestInput(AdminId), new RequestSetBoostsToUnblockRestrictions
        {
            Channel = new TInputChannel { ChannelId = GroupId, AccessHash = 0 },
            Boosts = 3
        });

        adminChecker.Verify(x => x.CheckAdminRightAsync(GroupId, AdminId, It.IsAny<Func<ChatAdminRights, bool>>(), null), Times.AtLeastOnce);
        commandBus.Verify(x => x.PublishAsync(
            It.Is<SetBoostsToUnblockRestrictionsCommand>(c => c.Boosts == 3),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [RequiresMongoDbFact]
    public async Task BoostsUnrestrict_bypasses_default_restrictions_and_slowmode_but_not_personal_bans()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var defaultRestricted = ChatBannedRights.CreateDefaultBannedRights();
        defaultRestricted.SendMessages = true;

        var group = MockChannel(GroupId, broadcast: false, boostsToUnblock: 2, slowModeEnabled: true, defaultBannedRights: defaultRestricted);
        var groupFull = new Mock<IChannelFullReadModel>(MockBehavior.Loose);
        groupFull.SetupGet(x => x.SlowModeSeconds).Returns(60);

        var chApp = new Mock<IChannelAppService>();
        chApp.Setup(x => x.GetAsync(It.IsAny<long>())).ReturnsAsync(group);
        chApp.Setup(x => x.GetAsync(It.IsAny<long?>())).ReturnsAsync(group);
        chApp.Setup(x => x.GetChannelFullAsync(GroupId)).ReturnsAsync(groupFull.Object);
        (await chApp.Object.GetAsync(GroupId)).ShouldNotBeNull();

        var memberNormal = new Mock<IChannelMemberReadModel>(MockBehavior.Loose);
        memberNormal.SetupGet(x => x.UserId).Returns(MemberId);
        memberNormal.SetupGet(x => x.BannedRights).Returns(0);

        var queryProcessor = new Mock<IQueryProcessor>(MockBehavior.Loose);
        queryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetChannelMemberByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(memberNormal.Object);
        queryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetReplyToMsgIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var boostService = new Mock<IBoostService>(MockBehavior.Loose);
        var slowModeTracker = new SlowModeTracker(mongo.Database);
        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var idGen = new Mock<IIdGenerator>(MockBehavior.Loose);
        idGen.Setup(x => x.NextIdAsync(It.IsAny<IdType>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(101);
        var entityService = new Mock<IMessageEntityService>(MockBehavior.Loose);
        entityService.Setup(x => x.ProcessAsync(It.IsAny<string?>(), It.IsAny<IEnumerable<IMessageEntity>?>(), It.IsAny<Peer?>(), It.IsAny<MessageEntityProcessingOptions?>()))
            .ReturnsAsync(new MessageEntityProcessingResult(null, []));
        var opts = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        opts.SetupGet(x => x.CurrentValue).Returns(new MyTelegramMessengerServerOptions());

        var sut = new MessageAppService(
            Mock.Of<IUrlAuthService>(),
            queryProcessor.Object,
            commandBus.Object,
            Mock.Of<IObjectMapper>(),
            new PeerHelper(),
            Mock.Of<IPhotoAppService>(),
            chApp.Object,
            Mock.Of<IUserAppService>(),
            Mock.Of<IPrivacyAppService>(),
            Mock.Of<IContactAppService>(),
            Mock.Of<IOffsetHelper>(),
            Mock.Of<IDataEncryptionHelper>(),
            opts.Object,
            idGen.Object,
            Mock.Of<IPrivateChatNoForwardsService>(),
            Mock.Of<IObjectMessageSender>(),
            Mock.Of<IScheduledMessageStore>(),
            Mock.Of<IVideoProcessingService>(),
            entityService.Object,
            Mock.Of<IQuickReplyService>(),
            boostService.Object,
            slowModeTracker);

        SendMessageInput MakeInput(long randId) => new(
            new RequestInfo(string.Empty, 0, 0, MemberId, 0, 0, 0, Guid.NewGuid(), 222, (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), DeviceType.Android),
            MemberId,
            new Peer(PeerType.Channel, GroupId),
            "hello",
            randId);

        // 1. Non-booster blocked by DefaultBannedRights.SendMessages -> CHAT_WRITE_FORBIDDEN
        boostService.Setup(x => x.HasUnrestrictBoostsAsync(group, MemberId, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        RpcException? exDefault = null;
        try
        {
            await sut.SendMessageAsync([MakeInput(1)]);
        }
        catch (RpcException rpcEx)
        {
            exDefault = rpcEx;
        }
        exDefault.ShouldNotBeNull();
        exDefault!.RpcError.Message.ShouldBe("CHAT_WRITE_FORBIDDEN");

        // 2. Booster (2 boosts) bypasses DefaultBannedRights AND slowmode, AND stamps FromBoostsApplied = 2
        boostService.Setup(x => x.HasUnrestrictBoostsAsync(group, MemberId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        boostService.Setup(x => x.GetUserActiveBoostCountAsync(GroupId, MemberId, It.IsAny<CancellationToken>())).ReturnsAsync(2);

        await sut.SendMessageAsync([MakeInput(2)]);
        await sut.SendMessageAsync([MakeInput(3)]); // Second immediate send still bypasses slowmode!
        commandBus.Verify(x => x.PublishAsync(
            It.Is<StartSendMessageCommand>(c => c.SendMessageItems[0].MessageItem.FromBoostsApplied == 2),
            It.IsAny<CancellationToken>()), Times.Exactly(2));

        // 3. Regular member when default rights allow sending still hits SLOWMODE_WAIT_X after first send
        var relaxedGroup = MockChannel(GroupId, broadcast: false, boostsToUnblock: 2, slowModeEnabled: true, defaultBannedRights: ChatBannedRights.CreateDefaultBannedRights());
        chApp.Setup(x => x.GetAsync(It.IsAny<long>())).ReturnsAsync(relaxedGroup);
        chApp.Setup(x => x.GetAsync(It.IsAny<long?>())).ReturnsAsync(relaxedGroup);
        boostService.Setup(x => x.HasUnrestrictBoostsAsync(relaxedGroup, MemberId, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var exSlow = await Should.ThrowAsync<RpcException>(() => sut.SendMessageAsync([MakeInput(4)]));
        exSlow.RpcError.ErrorCode.ShouldBe(420);
        exSlow.RpcError.Message.ShouldStartWith("SLOWMODE_WAIT_");

        // 4. Individually banned booster STILL gets USER_BANNED_IN_CHANNEL
        var personalBan = ChatBannedRights.CreateDefaultBannedRights();
        personalBan.SendMessages = true;
        memberNormal.SetupGet(x => x.BannedRights).Returns(personalBan.ToIntValue());
        memberNormal.SetupGet(x => x.UntilDate).Returns(int.MaxValue);
        boostService.Setup(x => x.HasUnrestrictBoostsAsync(relaxedGroup, MemberId, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var exBanned = await Should.ThrowAsync<RpcException>(() => sut.SendMessageAsync([MakeInput(5)]));
        exBanned.RpcError.Message.ShouldBe("USER_BANNED_IN_CHANNEL");
    }

    [RequiresMongoDbFact]
    public async Task SetEmojiStickers_enforces_boost_level_custom_emoji_type_and_allows_clearing()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var group = MockChannel(GroupId, broadcast: false);
        var chApp = new Mock<IChannelAppService>();
        chApp.Setup(x => x.GetAsync((long?)GroupId)).ReturnsAsync(group);

        var calc = new Mock<IBoostLevelCalculator>();
        var stickerStore = new Mock<IStickerSetStore>();
        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);

        var emojiDoc = new BsonDocument { ["StickerSetId"] = 777L, ["AccessHash"] = 888L, ["Emojis"] = true };
        var regularDoc = new BsonDocument { ["StickerSetId"] = 778L, ["AccessHash"] = 889L, ["Emojis"] = false };

        stickerStore.Setup(x => x.FindAsync(It.Is<IInputStickerSet>(s => s is TInputStickerSetID && ((TInputStickerSetID)s).Id == 777L), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StickerSetLookup(emojiDoc));
        stickerStore.Setup(x => x.FindAsync(It.Is<IInputStickerSet>(s => s is TInputStickerSetID && ((TInputStickerSetID)s).Id == 778L), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StickerSetLookup(regularDoc));
        stickerStore.Setup(x => x.GetStickerSetType(emojiDoc)).Returns(StickerSetType.CustomEmoji);
        stickerStore.Setup(x => x.GetStickerSetType(regularDoc)).Returns(StickerSetType.Regular);

        var handler = new SetEmojiStickersHandler(
            Mock.Of<IAccessHashHelper2>(),
            chApp.Object,
            Mock.Of<IChannelAdminRightsChecker>(),
            calc.Object,
            new AppConfigHelper(),
            stickerStore.Object,
            mongo.Database,
            commandBus.Object,
            Mock.Of<IEventBus>());

        // Non-emoji stickerset -> STICKERSET_INVALID
        var exRegular = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(RequestInput(OwnerId),
            new RequestSetEmojiStickers
            {
                Channel = new TInputChannel { ChannelId = GroupId, AccessHash = 0 },
                Stickerset = new TInputStickerSetID { Id = 778L, AccessHash = 889L }
            }));
        exRegular.RpcError.Message.ShouldBe("STICKERSET_INVALID");

        // Boost level 3 (< 4) -> BOOSTS_REQUIRED
        calc.Setup(x => x.GetLevelAsync(GroupId)).ReturnsAsync(3);
        var exBoost = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(RequestInput(OwnerId),
            new RequestSetEmojiStickers
            {
                Channel = new TInputChannel { ChannelId = GroupId, AccessHash = 0 },
                Stickerset = new TInputStickerSetID { Id = 777L, AccessHash = 888L }
            }));
        exBoost.RpcError.Message.ShouldBe("BOOSTS_REQUIRED");

        // Boost level 4 -> succeeds and publishes SetEmojiStickersCommand
        calc.Setup(x => x.GetLevelAsync(GroupId)).ReturnsAsync(4);
        await handler.HandleAsync(RequestInput(OwnerId), new RequestSetEmojiStickers
        {
            Channel = new TInputChannel { ChannelId = GroupId, AccessHash = 0 },
            Stickerset = new TInputStickerSetID { Id = 777L, AccessHash = 888L }
        });
        commandBus.Verify(x => x.PublishAsync(
            It.Is<SetEmojiStickersCommand>(c => c.StickerSetId == 777L),
            It.IsAny<CancellationToken>()), Times.Once);

        // Clearing with Empty allowed even at level 0
        calc.Setup(x => x.GetLevelAsync(GroupId)).ReturnsAsync(0);
        await handler.HandleAsync(RequestInput(OwnerId), new RequestSetEmojiStickers
        {
            Channel = new TInputChannel { ChannelId = GroupId, AccessHash = 0 },
            Stickerset = new TInputStickerSetEmpty()
        });
        commandBus.Verify(x => x.PublishAsync(
            It.Is<SetEmojiStickersCommand>(c => c.StickerSetId == null),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RestrictSponsoredMessages_enforces_broadcast_owner_and_level_50()
    {
        var broadcast = MockChannel(BroadcastId, broadcast: true);
        var group = MockChannel(GroupId, broadcast: false);
        var chApp = new Mock<IChannelAppService>();
        chApp.Setup(x => x.GetAsync((long?)BroadcastId)).ReturnsAsync(broadcast);
        chApp.Setup(x => x.GetAsync((long?)GroupId)).ReturnsAsync(group);

        var calc = new Mock<IBoostLevelCalculator>();
        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);

        var handler = new RestrictSponsoredMessagesHandler(
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(),
            chApp.Object,
            Mock.Of<IChannelAdminRightsChecker>(),
            calc.Object,
            new AppConfigHelper(),
            commandBus.Object,
            Mock.Of<IEventBus>());

        // Supergroup rejected
        var exGroup = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(RequestInput(OwnerId),
            new RequestRestrictSponsoredMessages
            {
                Channel = new TInputChannel { ChannelId = GroupId, AccessHash = 0 },
                Restricted = true
            }));
        exGroup.RpcError.Message.ShouldBe("CHANNEL_INVALID");

        // Level 49 (< 50) rejected
        calc.Setup(x => x.GetLevelAsync(BroadcastId)).ReturnsAsync(49);
        var exBoost = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(RequestInput(OwnerId),
            new RequestRestrictSponsoredMessages
            {
                Channel = new TInputChannel { ChannelId = BroadcastId, AccessHash = 0 },
                Restricted = true
            }));
        exBoost.RpcError.Message.ShouldBe("BOOSTS_REQUIRED");

        // Level 50 allowed
        calc.Setup(x => x.GetLevelAsync(BroadcastId)).ReturnsAsync(50);
        await handler.HandleAsync(RequestInput(OwnerId), new RequestRestrictSponsoredMessages
        {
            Channel = new TInputChannel { ChannelId = BroadcastId, AccessHash = 0 },
            Restricted = true
        });
        commandBus.Verify(x => x.PublishAsync(
            It.Is<RestrictSponsoredMessagesCommand>(c => c.Restricted),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [RequiresMongoDbFact]
    public async Task ChannelStories_CanSendStory_enforces_boost_level_and_daily_quota()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var storyAccess = new Mock<IStoryAccessService>(MockBehavior.Loose);
        storyAccess.Setup(x => x.ResolveOwnedPeerAsync(It.IsAny<IInputPeer?>(), OwnerId, StoryRight.Post))
            .ReturnsAsync((BroadcastId, StoryHelper.PeerTypeChannel));

        var calc = new Mock<IBoostLevelCalculator>();
        var handler = new CanSendStoryHandler(
            mongo.Database,
            Mock.Of<IUserAppService>(),
            storyAccess.Object,
            new StoryConfigProvider(new AppConfigHelper()),
            calc.Object,
            Mock.Of<IAccessHashHelper2>());

        var peer = new TInputPeerChannel { ChannelId = BroadcastId, AccessHash = 0 };

        // Level 0 -> BOOSTS_REQUIRED
        calc.Setup(x => x.GetLevelAsync(BroadcastId)).ReturnsAsync(0);
        var ex0 = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(RequestInput(OwnerId), new RequestCanSendStory { Peer = peer }));
        ex0.RpcError.Message.ShouldBe("BOOSTS_REQUIRED");

        // Level 2, 0 posted -> CountRemains == 2
        calc.Setup(x => x.GetLevelAsync(BroadcastId)).ReturnsAsync(2);
        var res = Unwrap<TCanSendStoryCount>(await handler.HandleAsync(RequestInput(OwnerId), new RequestCanSendStory { Peer = peer }));
        res.CountRemains.ShouldBe(2);

        // Insert 2 stories posted within last 24h -> STORIES_TOO_MUCH
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await mongo.Database.GetCollection<StoryDocument>("stories").InsertManyAsync([
            new StoryDocument { Id = ObjectId.GenerateNewId(), OwnerPeerId = BroadcastId, OwnerPeerType = StoryHelper.PeerTypeChannel, StoryId = 1, Date = now - 60, ExpireDate = now + 86400 },
            new StoryDocument { Id = ObjectId.GenerateNewId(), OwnerPeerId = BroadcastId, OwnerPeerType = StoryHelper.PeerTypeChannel, StoryId = 2, Date = now - 30, ExpireDate = now + 86400 }
        ]);

        var exFull = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(RequestInput(OwnerId), new RequestCanSendStory { Peer = peer }));
        exFull.RpcError.Message.ShouldBe("STORIES_TOO_MUCH");
    }

    [RequiresMongoDbFact]
    public async Task LaunchPrepaidGiveaway_returns_Updates_and_records_boosts_immediately()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await mongo.Database.GetCollection<BsonDocument>("giveaways").InsertOneAsync(new BsonDocument
        {
            ["_id"] = "prepaid-gw-101",
            ["GiveawayId"] = 101L,
            ["ChannelId"] = BroadcastId,
            ["Status"] = "prepaid",
            ["Type"] = "premium",
            ["Winners"] = 2,
            ["Months"] = 3,
            ["UntilDate"] = now + 3600
        });

        var queryProcessor = new Mock<IQueryProcessor>(MockBehavior.Loose);
        queryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetChannelByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockChannel(BroadcastId, broadcast: true));

        var boostService = new Mock<IBoostService>(MockBehavior.Loose);
        var appConfigHelper = new AppConfigHelper();
        var peerHelper = new PeerHelper();
        var accessHashHelper = Mock.Of<IAccessHashHelper2>();
        var idGenerator = new Mock<IIdGenerator>();
        var nextId = 50;
        idGenerator.Setup(x => x.NextIdAsync(IdType.MessageId, It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => nextId++);

        var validator = new MyTelegram.Messenger.Services.Giveaways.GiveawayValidator(
            peerHelper,
            accessHashHelper,
            queryProcessor.Object,
            appConfigHelper,
            new CountryHelper(),
            Microsoft.Extensions.Options.Options.Create(new MyTelegram.Messenger.Options.PremiumOptions()));
        var giveawayService = new MyTelegram.Messenger.Services.Giveaways.GiveawayService(
            mongo.Database,
            Mock.Of<IMessageAppService>(),
            idGenerator.Object,
            boostService.Object,
            appConfigHelper,
            NullLogger<MyTelegram.Messenger.Services.Giveaways.GiveawayService>.Instance);

        var handler = new LaunchPrepaidGiveawayHandler(
            mongo.Database,
            peerHelper,
            accessHashHelper,
            Mock.Of<IPremiumPurchaseGate>(),
            Mock.Of<MyTelegram.Messenger.Services.Payments.IStarsPurchaseGate>(),
            validator,
            giveawayService);

        var result = await handler.HandleAsync(RequestInput(OwnerId), new RequestLaunchPrepaidGiveaway
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastId, AccessHash = 0 },
            GiveawayId = 101L,
            Purpose = new TInputStorePaymentPremiumGiveaway
            {
                BoostPeer = new TInputPeerChannel { ChannelId = BroadcastId, AccessHash = 0 },
                RandomId = 555,
                UntilDate = now + 7200,
                Currency = "RUB",
                Amount = 1000
            }
        });

        // Regression test: previously returned null! with ReqMsgId=0, hanging clients forever.
        var unwrapped = Unwrap<TUpdates>(result);
        unwrapped.ShouldNotBeNull();
        boostService.Verify(x => x.RecordGiveawayBoostsAsync(
            "prepaid-gw-101",
            BroadcastId,
            51,
            2,
            4,
            It.IsAny<int>(),
            null,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [RequiresMongoDbFact]
    public async Task SendMessageHandler_releases_dedup_key_on_slowmode_so_retry_with_same_random_id_succeeds()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var keys = new HashSet<string>();
        var redisDb = InMemoryDedupRedisProxy.Create(keys);
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(x => x.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(redisDb);

        var attempts = 0;
        var messageAppService = new Mock<IMessageAppService>();
        messageAppService
            .Setup(x => x.SendMessageAsync(It.IsAny<List<SendMessageInput>>()))
            .Returns(() =>
            {
                attempts++;
                if (attempts == 1)
                {
                    RpcErrors.RpcErrors420.SlowModeWaitX.ThrowRpcError(30);
                }

                return Task.CompletedTask;
            });

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor
            .Setup(x => x.ProcessAsync(It.IsAny<GetChannelByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockChannel(GroupId, broadcast: false));

        var handler = new SendMessageHandler(
            messageAppService.Object,
            new PeerHelper(),
            Mock.Of<IChannelAppService>(),
            Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions()),
            queryProcessor.Object,
            redis.Object,
            mongo.Database,
            Mock.Of<IBotFatherBotService>(),
            Mock.Of<IPremiumBotService>(),
            Mock.Of<IObjectMessageSender>(),
            Mock.Of<IPrivacyAppService>(),
            Mock.Of<IMessageEffectAppService>(),
            NullLogger<SendMessageHandler>.Instance,
            Mock.Of<IBotBroadcastLimiter>());

        var request = new RequestSendMessage
        {
            Peer = new TInputPeerChannel { ChannelId = GroupId, AccessHash = 0 },
            Message = "hello after slowmode",
            RandomId = 987654321L
        };

        var ex = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(RequestInput(MemberId), request));
        ex.RpcError.Message.ShouldBe("SLOWMODE_WAIT_30");
        keys.ShouldBeEmpty();

        // Retry with the exact same random_id must execute SendMessageAsync again instead of hanging with null!
        await handler.HandleAsync(RequestInput(MemberId), request);
        attempts.ShouldBe(2);
    }

    private class InMemoryDedupRedisProxy : DispatchProxy
    {
        private HashSet<string> _keys = [];

        public static IDatabase Create(HashSet<string> keys)
        {
            var proxy = Create<IDatabase, InMemoryDedupRedisProxy>();
            ((InMemoryDedupRedisProxy)(object)proxy)._keys = keys;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var key = args is { Length: > 0 } ? args[0]?.ToString() ?? string.Empty : string.Empty;
            if (targetMethod?.Name == nameof(IDatabaseAsync.StringSetAsync))
            {
                return Task.FromResult(_keys.Add(key));
            }

            if (targetMethod?.Name == nameof(IDatabaseAsync.KeyDeleteAsync))
            {
                return Task.FromResult(_keys.Remove(key));
            }

            throw new NotSupportedException($"Unexpected Redis call: {targetMethod?.Name}");
        }
    }
}
