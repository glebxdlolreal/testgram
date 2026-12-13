using System.Reflection;
using EventFlow;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Domain.Shared;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Help;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Giveaways;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Tests.Premium;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Payments;
using MyTelegram.Services.Services;
using Shouldly;

namespace MyTelegram.Messenger.Tests.Giveaways;

public class GiveawayFeaturesTests
{
    private const long OwnerId = 10001;
    private const long AdminId = 10002;
    private const long MemberA = 20001;
    private const long MemberB = 20002;
    private const long MemberUs = 20003;
    private const long MemberOld = 20004;
    private const long MemberLeft = 20005;
    private const long BotUser = 20006;
    private const long DeletedUser = 20007;
    private const long FriendId = 20008;

    private const long MainChannelId = 300001;
    private const long ExtraChannelId = 300002;
    private const long SupergroupId = 300003;

    private static IRequestInput RequestInput(long userId)
    {
        var input = new Mock<IRequestInput>();
        input.SetupGet(x => x.UserId).Returns(userId);
        input.SetupGet(x => x.ReqMsgId).Returns(1L);
        input.SetupGet(x => x.AuthKeyId).Returns(100L);
        input.SetupGet(x => x.PermAuthKeyId).Returns(100L);
        input.SetupGet(x => x.Layer).Returns(Layers.LayerLatest);
        return input.Object;
    }

    private static IChannelReadModel MockChannel(
        long channelId,
        long creatorId = OwnerId,
        bool broadcast = true,
        string? username = "public_channel",
        params (long UserId, bool PostMessages)[] admins)
    {
        var ch = new Mock<IChannelReadModel>();
        ch.SetupGet(x => x.ChannelId).Returns(channelId);
        ch.SetupGet(x => x.CreatorId).Returns(creatorId);
        ch.SetupGet(x => x.Broadcast).Returns(broadcast);
        ch.SetupGet(x => x.MegaGroup).Returns(!broadcast);
        ch.SetupGet(x => x.Title).Returns($"Channel {channelId}");
        ch.SetupGet(x => x.UserName).Returns(username);
        ch.SetupGet(x => x.IsDeleted).Returns(false);
        ch.SetupGet(x => x.IsMonoforum).Returns(false);
        var adminList = admins.Select(a => new ChatAdmin(
            creatorId,
            true,
            a.UserId,
            new ChatAdminRights(
                changeInfo: false,
                postMessages: a.PostMessages,
                editMessages: false,
                deleteMessages: true,
                banUsers: false,
                inviteUsers: false,
                pinMessages: false,
                addAdmins: false,
                anonymous: false,
                manageCall: false,
                other: false,
                manageTopics: false,
                postStories: false,
                editStories: false,
                deleteStories: false,
                manageDirectMessages: false,
                manageRanks: false),
            "admin")).ToList();
        ch.SetupGet(x => x.AdminList).Returns(adminList);
        return ch.Object;
    }

    private static IUserReadModel MockUser(long userId, string phone = "79161234567", bool bot = false, bool deleted = false, bool premium = false)
    {
        var u = new Mock<IUserReadModel>();
        u.SetupGet(x => x.UserId).Returns(userId);
        u.SetupGet(x => x.PhoneNumber).Returns(phone);
        u.SetupGet(x => x.FirstName).Returns($"User{userId}");
        u.SetupGet(x => x.Bot).Returns(bot);
        u.SetupGet(x => x.IsDeleted).Returns(deleted);
        u.SetupGet(x => x.Premium).Returns(premium);
        return u.Object;
    }

    private static T Unwrap<T>(IObject? result) where T : class =>
        result is TRpcResult rpc ? (T)rpc.Result : (T)result!;

    private static async Task<object?> InvokeCoreAsync(object handler, long userId, object request)
    {
        var method = handler.GetType().GetMethod("HandleCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(handler, [RequestInput(userId), request])!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task);
    }

    private static GiveawayValidator CreateValidator(IQueryProcessor queryProcessor) =>
        new(
            new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            queryProcessor,
            new AppConfigHelper(),
            new CountryHelper(),
            Microsoft.Extensions.Options.Options.Create(new PremiumOptions()));

    [Fact]
    public async Task GetPremiumGiftCodeOptions_validates_boost_peer_admin_rights()
    {
        var qp = new Mock<IQueryProcessor>(MockBehavior.Loose);
        qp.Setup(x => x.ProcessAsync(It.Is<GetChannelByIdQuery>(q => q.ChannelId == MainChannelId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockChannel(MainChannelId, creatorId: OwnerId, broadcast: true));

        var validator = CreateValidator(qp.Object);
        var handler = new GetPremiumGiftCodeOptionsHandler(
            Microsoft.Extensions.Options.Options.Create(new PremiumOptions()),
            PremiumPricingAndLimitTests.Gate(blocked: false).Object,
            PremiumSubscriptionTests.Pricing(),
            validator);

        // Non-admin receives CHAT_ADMIN_REQUIRED.
        var exAdmin = await Should.ThrowAsync<RpcException>(() => InvokeCoreAsync(handler, MemberA,
            new RequestGetPremiumGiftCodeOptions { BoostPeer = new TInputPeerChannel { ChannelId = MainChannelId } }));
        exAdmin.RpcError.Message.ShouldBe("CHAT_ADMIN_REQUIRED");

        // Non-channel peer receives BOOST_PEER_INVALID.
        var exPeer = await Should.ThrowAsync<RpcException>(() => InvokeCoreAsync(handler, OwnerId,
            new RequestGetPremiumGiftCodeOptions { BoostPeer = new TInputPeerUser { UserId = MemberA } }));
        exPeer.RpcError.Message.ShouldBe("BOOST_PEER_INVALID");

        // Owner receives giveaway quantities (1..10 + 25/50/100) without XTR.
        var result = (TVector<IPremiumGiftCodeOption>)(await InvokeCoreAsync(handler, OwnerId,
            new RequestGetPremiumGiftCodeOptions { BoostPeer = new TInputPeerChannel { ChannelId = MainChannelId } }))!;
        result.Cast<TPremiumGiftCodeOption>().ShouldNotContain(o => o.Currency == "XTR");
        result.Cast<TPremiumGiftCodeOption>().Select(o => o.Users).Distinct().ShouldContain(25);
        result.Cast<TPremiumGiftCodeOption>().Select(o => o.Users).Distinct().ShouldContain(100);
    }

    [Fact]
    public async Task GetStarsGiveawayOptions_returns_empty_when_stars_blocked()
    {
        var blockedHandler = new GetStarsGiveawayOptionsHandler(
            PremiumSubscriptionTests.Pricing(),
            PremiumSubscriptionTests.StarsGate(blocked: true).Object);
        var blockedOptions = (TVector<IStarsGiveawayOption>)(await InvokeCoreAsync(blockedHandler, OwnerId,
            new RequestGetStarsGiveawayOptions()))!;
        blockedOptions.ShouldBeEmpty();

        var allowedHandler = new GetStarsGiveawayOptionsHandler(
            PremiumSubscriptionTests.Pricing(),
            PremiumSubscriptionTests.StarsGate(blocked: false).Object);
        var allowedOptions = (TVector<IStarsGiveawayOption>)(await InvokeCoreAsync(allowedHandler, OwnerId,
            new RequestGetStarsGiveawayOptions()))!;
        allowedOptions.Count.ShouldBe(StarsCatalog.GiveawayOffers.Length);
    }

    [Fact]
    public async Task GetAppConfig_disables_giveaway_gifts_purchase_available_when_premium_blocked()
    {
        var appConfigHelper = new AppConfigHelper();
        var handler = new GetAppConfigHandler(
            appConfigHelper,
            Mock.Of<MyTelegram.Messenger.Services.Emoji.IEmojiSoundAppConfigBuilder>(),
            Mock.Of<MyTelegram.Messenger.Services.Transcription.ITranscriptionAppConfigBuilder>(),
            PremiumPricingAndLimitTests.Gate(blocked: true).Object,
            PremiumSubscriptionTests.StarsGate(blocked: false).Object,
            Mock.Of<MyTelegram.Messenger.Services.StarsSubscriptions.IStarsSubscriptionSuggestionService>(),
            Mock.Of<IUserAppService>(),
            Mock.Of<MyTelegram.Messenger.Services.Interfaces.IDismissedSuggestionAppService>(),
            Mock.Of<MyTelegram.Messenger.Services.Interfaces.IFactCheckService>());

        var cfg = (MyTelegram.Schema.Help.TAppConfig)(await InvokeCoreAsync(handler, OwnerId,
            new MyTelegram.Schema.Help.RequestGetAppConfig { Hash = 0 }))!;
        var values = ((TJsonObject)cfg.Config).Value.OfType<TJsonObjectValue>().ToDictionary(v => v.Key, v => v.Value);
        values["giveaway_gifts_purchase_available"].ShouldBeOfType<TJsonBool>().Value.ShouldBeFalse();
    }

    [Fact]
    public async Task GiveawayValidator_enforces_dates_countries_additional_peers_description_and_privacy()
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var qp = new Mock<IQueryProcessor>(MockBehavior.Loose);
        qp.Setup(x => x.ProcessAsync(It.Is<GetChannelByIdQuery>(q => q.ChannelId == MainChannelId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockChannel(MainChannelId, creatorId: OwnerId));
        qp.Setup(x => x.ProcessAsync(It.Is<GetChannelByIdQuery>(q => q.ChannelId == ExtraChannelId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockChannel(ExtraChannelId, creatorId: OwnerId));
        qp.Setup(x => x.ProcessAsync(It.Is<GetUserByIdQuery>(q => q.UserId == MemberA), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockUser(MemberA));
        qp.Setup(x => x.ProcessAsync(It.Is<GetGlobalPrivacySettingsQuery>(q => q.UserId == MemberA), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GlobalPrivacySettings(false, false, false, false, false, null, DisallowPremiumGifts: true));

        var validator = CreateValidator(qp.Object);
        var boostPeer = new TInputPeerChannel { ChannelId = MainChannelId };

        // Past until_date
        (await Should.ThrowAsync<RpcException>(() => validator.ValidatePremiumGiveawayAsync(
            RequestInput(OwnerId),
            new TInputStorePaymentPremiumGiveaway { BoostPeer = boostPeer, UntilDate = now - 10, Currency = "RUB", Amount = 100 },
            winners: 1, months: 3))).RpcError.Message.ShouldBe("UNTIL_DATE_INVALID");

        // > 31 days until_date
        (await Should.ThrowAsync<RpcException>(() => validator.ValidatePremiumGiveawayAsync(
            RequestInput(OwnerId),
            new TInputStorePaymentPremiumGiveaway { BoostPeer = boostPeer, UntilDate = now + 40 * 86400, Currency = "RUB", Amount = 100 },
            winners: 1, months: 3))).RpcError.Message.ShouldBe("UNTIL_DATE_INVALID");

        // Invalid ISO2 country
        (await Should.ThrowAsync<RpcException>(() => validator.ValidatePremiumGiveawayAsync(
            RequestInput(OwnerId),
            new TInputStorePaymentPremiumGiveaway
            {
                BoostPeer = boostPeer,
                UntilDate = now + 3600,
                CountriesIso2 = ["XX"],
                Currency = "RUB",
                Amount = 100
            },
            winners: 1, months: 3))).RpcError.Message.ShouldBe("COUNTRY_INVALID");

        // Prize description > 128 chars
        (await Should.ThrowAsync<RpcException>(() => validator.ValidatePremiumGiveawayAsync(
            RequestInput(OwnerId),
            new TInputStorePaymentPremiumGiveaway
            {
                BoostPeer = boostPeer,
                UntilDate = now + 3600,
                PrizeDescription = new string('A', 129),
                Currency = "RUB",
                Amount = 100
            },
            winners: 1, months: 3))).RpcError.Message.ShouldBe("PRIZE_DESCRIPTION_INVALID");

        // Self channel in AdditionalPeers
        (await Should.ThrowAsync<RpcException>(() => validator.ValidatePremiumGiveawayAsync(
            RequestInput(OwnerId),
            new TInputStorePaymentPremiumGiveaway
            {
                BoostPeer = boostPeer,
                AdditionalPeers = [boostPeer],
                UntilDate = now + 3600,
                Currency = "RUB",
                Amount = 100
            },
            winners: 1, months: 3))).RpcError.Message.ShouldBe("PEER_ID_INVALID");

        // Invalid Stars giveaway winners option
        (await Should.ThrowAsync<RpcException>(() => validator.ValidateStarsGiveawayAsync(
            RequestInput(OwnerId),
            new TInputStorePaymentStarsGiveaway
            {
                BoostPeer = boostPeer,
                Stars = 500,
                Users = 99,
                UntilDate = now + 3600,
                Currency = "RUB",
                Amount = 84900
            }))).RpcError.Message.ShouldBe("OPTION_INVALID");

        // Direct personal gift code respects recipient's DisallowPremiumGifts privacy
        (await Should.ThrowAsync<RpcException>(() => validator.ValidatePremiumGiftCodeAsync(
            RequestInput(OwnerId),
            new TInputStorePaymentPremiumGiftCode
            {
                Users = [new TInputUser { UserId = MemberA }],
                Currency = "RUB",
                Amount = 104900
            }))).RpcError.Message.ShouldBe("USER_PRIVACY_RESTRICTED");
    }

    [RequiresMongoDbFact]
    public async Task LaunchPrepaidGiveaway_supports_objectId_preserves_purpose_fields_records_exact_stars_boosts_and_blocks_relaunch()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var prepaidObjectId = ObjectId.GenerateNewId();

        // Exact layout written by @PremiumBot (PrepayGiveawayAsync): _id is ObjectId, not string!
        await mongo.Database.GetCollection<BsonDocument>("giveaways").InsertOneAsync(new BsonDocument
        {
            ["_id"] = prepaidObjectId,
            ["GiveawayId"] = 777001L,
            ["ChannelId"] = MainChannelId,
            ["Status"] = "prepaid",
            ["Type"] = "stars",
            ["Winners"] = 5,
            ["Stars"] = 1000L,
            ["Boosts"] = 2,
            ["UntilDate"] = 0,
            ["PurchasedBy"] = OwnerId,
            ["CreatedAt"] = DateTime.UtcNow
        });

        var qp = new Mock<IQueryProcessor>(MockBehavior.Loose);
        qp.Setup(x => x.ProcessAsync(It.Is<GetChannelByIdQuery>(q => q.ChannelId == MainChannelId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockChannel(MainChannelId, creatorId: OwnerId));
        qp.Setup(x => x.ProcessAsync(It.Is<GetChannelByIdQuery>(q => q.ChannelId == ExtraChannelId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockChannel(ExtraChannelId, creatorId: OwnerId));

        var sentMessages = new List<SendMessageInput>();
        var messageApp = new Mock<IMessageAppService>();
        messageApp.Setup(x => x.SendMessageAsync(It.IsAny<List<SendMessageInput>>()))
            .Callback<List<SendMessageInput>>(list => sentMessages.AddRange(list))
            .Returns(Task.CompletedTask);

        var nextMsgId = 100;
        var idGen = new Mock<IIdGenerator>();
        idGen.Setup(x => x.NextIdAsync(IdType.MessageId, MainChannelId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => nextMsgId++);

        var boostService = new Mock<IBoostService>(MockBehavior.Loose);
        var validator = CreateValidator(qp.Object);
        var service = new GiveawayService(
            mongo.Database,
            messageApp.Object,
            idGen.Object,
            boostService.Object,
            new AppConfigHelper(),
            NullLogger<GiveawayService>.Instance);

        var handler = new LaunchPrepaidGiveawayHandler(
            mongo.Database,
            new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            PremiumPricingAndLimitTests.Gate(false).Object,
            PremiumSubscriptionTests.StarsGate(false).Object,
            validator,
            service);

        var request = new RequestLaunchPrepaidGiveaway
        {
            Peer = new TInputPeerChannel { ChannelId = MainChannelId },
            GiveawayId = 777001L,
            Purpose = new TInputStorePaymentStarsGiveaway
            {
                OnlyNewSubscribers = true,
                WinnersAreVisible = true,
                Stars = 1000,
                Users = 5,
                BoostPeer = new TInputPeerChannel { ChannelId = MainChannelId },
                AdditionalPeers = [new TInputPeerChannel { ChannelId = ExtraChannelId }],
                CountriesIso2 = ["ru"],
                PrizeDescription = "Bonus Hoodie",
                RandomId = 999888L,
                UntilDate = now + 3600,
                Currency = "RUB",
                Amount = 167900
            }
        };

        var result = await handler.HandleAsync(RequestInput(OwnerId), request);
        Unwrap<TUpdates>(result).ShouldNotBeNull();

        // Both MessageActionGiveawayLaunch (msg 100) and MessageMediaGiveaway (msg 101) must be sent.
        sentMessages.Count.ShouldBe(2);
        sentMessages[0].MessageId.ShouldBe(100);
        var launchAction = sentMessages[0].MessageAction.ShouldBeOfType<TMessageActionGiveawayLaunch>();
        launchAction.Stars.ShouldBe(1000L);

        sentMessages[1].MessageId.ShouldBe(101);
        var media = sentMessages[1].Media.ShouldBeOfType<TMessageMediaGiveaway>();
        media.OnlyNewSubscribers.ShouldBeTrue();
        media.WinnersAreVisible.ShouldBeTrue();
        media.Channels.ShouldBe([MainChannelId, ExtraChannelId]);
        media.CountriesIso2.ShouldBe(["RU"]);
        media.PrizeDescription.ShouldBe("Bonus Hoodie");
        media.Stars.ShouldBe(1000L);
        media.Months.ShouldBeNull();
        media.Quantity.ShouldBe(5);

        // Stars boost must be recorded as exactly 1 entry with yearly_boosts = 2 and launchMsgId = 101.
        boostService.Verify(x => x.RecordStarsGiveawayBoostAsync(
            prepaidObjectId.ToString(),
            MainChannelId,
            101,
            2,
            It.IsAny<int>(),
            1000L,
            It.IsAny<CancellationToken>()), Times.Once);

        // Re-launching the same prepaid giveaway must fail.
        var ex = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(RequestInput(OwnerId), request));
        ex.RpcError.Message.ShouldBe("PEER_ID_INVALID");
    }

    [RequiresMongoDbFact]
    public async Task DirectChannelGiftCode_and_Check_Apply_GiftCode_lifecycle_with_regift_and_slug_privacy()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var sentMessages = new List<SendMessageInput>();
        var messageApp = new Mock<IMessageAppService>();
        messageApp.Setup(x => x.SendMessageAsync(It.IsAny<List<SendMessageInput>>()))
            .Callback<List<SendMessageInput>>(list => sentMessages.AddRange(list))
            .Returns(Task.CompletedTask);

        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(x => x.GetAsync(It.IsAny<long?>())).ReturnsAsync(MockChannel(MainChannelId, creatorId: OwnerId));

        var boostService = new BoostService(
            mongo.Database,
            Mock.Of<IUserAppService>(),
            channelApp.Object,
            Mock.Of<ICommandBus>(),
            Mock.Of<IQueryProcessor>(),
            Mock.Of<IBoostLevelCalculator>(),
            Mock.Of<IChannelBoostLevelCache>(),
            Mock.Of<IChatConverterService>(),
            Mock.Of<IUserConverterService>(),
            Mock.Of<MyTelegram.Messenger.Services.Bots.IBotUpdatesSender>(),
            Mock.Of<IEventBus>(),
            Mock.Of<IOptionsMonitor<MyTelegramMessengerServerOptions>>(m => m.CurrentValue == new MyTelegramMessengerServerOptions()),
            NullLogger<BoostService>.Instance);

        var giveawayService = new GiveawayService(
            mongo.Database,
            messageApp.Object,
            Mock.Of<IIdGenerator>(),
            boostService,
            new AppConfigHelper(),
            NullLogger<GiveawayService>.Instance);

        var giftText = new TTextWithEntities { Text = "Enjoy Premium!", Entities = [] };
        var slugs = await giveawayService.DeliverChannelGiftCodesAsync(
            RequestInput(OwnerId), MainChannelId, [MemberA], months: 3, currency: "RUB", totalAmount: 104900, message: giftText);
        slugs.Count.ShouldBe(1);
        var slug = slugs[0];

        // Service message TMessageActionGiftCode sent to MemberA with BoostPeer and Message.
        sentMessages.Count.ShouldBe(1);
        var action = sentMessages[0].MessageAction.ShouldBeOfType<TMessageActionGiftCode>();
        action.ViaGiveaway.ShouldBeFalse();
        action.BoostPeer.ShouldBeOfType<TPeerChannel>().ChannelId.ShouldBe(MainChannelId);
        action.Days.ShouldBe(PremiumDuration.DaysFromMonths(3)); // 91 days
        action.Slug.ShouldBe(slug);
        action.Message.ShouldNotBeNull();

        // Security check: another admin MUST NOT see the unredeemed gift slug in channel_boosts!
        var boostDoc = await mongo.Database.GetCollection<BsonDocument>(BoostSlotHelper.CollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("UsedGiftSlug", slug)).FirstAsync();
        var parsedBoost = BoostDocumentReader.Parse(boostDoc);
        parsedBoost.ToTBoost(AdminId).UsedGiftSlug.ShouldBeNull();
        parsedBoost.ToTBoost(MemberA).UsedGiftSlug.ShouldBe(slug);

        // CheckGiftCode BEFORE activation: returns ToId = MemberA, FromId = Channel, Days = 91, GiveawayMsgId = null.
        var userApp = new Mock<IUserAppService>();
        userApp.Setup(x => x.GetListAsync(It.IsAny<IEnumerable<long>>()))
            .ReturnsAsync([MockUser(MemberA)]);
        var chatConv = new Mock<IChatConverterService>();
        chatConv.Setup(x => x.GetChannelAsync(It.IsAny<IRequestWithAccessHashKeyId>(), MainChannelId, false, false, false))
            .ReturnsAsync(new TChannel { Id = MainChannelId, Title = "Main", Photo = new TChatPhotoEmpty() });
        var userConv = new Mock<IUserConverterService>();
        userConv.Setup(x => x.ToUser(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IUserReadModel>(), It.IsAny<IReadOnlyCollection<IPhotoReadModel>?>(), It.IsAny<IContactReadModel?>(), It.IsAny<IContactReadModel?>(), It.IsAny<IReadOnlyCollection<IPrivacyReadModel>?>()))
            .Returns((IRequestWithAccessHashKeyId _, IUserReadModel u, IReadOnlyCollection<IPhotoReadModel>? _, IContactReadModel? _, IContactReadModel? _, IReadOnlyCollection<IPrivacyReadModel>? _) =>
                new TUser { Id = u.UserId, FirstName = u.FirstName });

        var checkHandler = new CheckGiftCodeHandler(mongo.Database, userApp.Object, chatConv.Object, userConv.Object);
        var checkedCode = (TCheckedGiftCode)(await InvokeCoreAsync(checkHandler, AdminId, new RequestCheckGiftCode { Slug = slug }))!;
        checkedCode.ViaGiveaway.ShouldBeFalse();
        checkedCode.FromId.ShouldBeOfType<TPeerChannel>().ChannelId.ShouldBe(MainChannelId);
        checkedCode.ToId.ShouldBe(MemberA);
        checkedCode.GiveawayMsgId.ShouldBeNull();
        checkedCode.Days.ShouldBe(91);
        checkedCode.UsedDate.ShouldBeNull();
        checkedCode.Chats.Count.ShouldBe(1);
        checkedCode.Users.Count.ShouldBe(1);

        // Invalid slug throws GIFT_SLUG_INVALID (not SLUG_INVALID).
        (await Should.ThrowAsync<RpcException>(() => InvokeCoreAsync(checkHandler, MemberA, new RequestCheckGiftCode { Slug = "nonexistent" })))
            .RpcError.Message.ShouldBe("GIFT_SLUG_INVALID");

        // ApplyGiftCode: MemberA already has Premium -> PREMIUM_SUB_ACTIVE_UNTIL_X, slug stays unused.
        var premiumSub = new Mock<IPremiumSubscriptionService>();
        premiumSub.Setup(x => x.GetExpiresAtAsync(MemberA)).ReturnsAsync(now + 10000);
        premiumSub.Setup(x => x.GetExpiresAtAsync(FriendId)).ReturnsAsync((long?)null);
        premiumSub.Setup(x => x.GrantAsync(FriendId, 91, "gift-code", OwnerId, false, false))
            .ReturnsAsync(new PremiumGrantResult(now + 91 * 86400, true));

        var applyHandler = new ApplyGiftCodeHandler(
            mongo.Database,
            premiumSub.Object,
            PremiumPricingAndLimitTests.Gate(false).Object,
            Mock.Of<IObjectMessageSender>(),
            boostService);

        var activeEx = await Should.ThrowAsync<RpcException>(() => InvokeCoreAsync(applyHandler, MemberA, new RequestApplyGiftCode { Slug = slug }));
        activeEx.RpcError.Message.ShouldBe($"PREMIUM_SUB_ACTIVE_UNTIL_{now + 10000}");

        // Re-gift: FriendId (different user than ToId!) redeems the unused slug cleanly, without duplicate personal boost slots.
        await InvokeCoreAsync(applyHandler, FriendId, new RequestApplyGiftCode { Slug = slug });
        premiumSub.Verify(x => x.GrantAsync(FriendId, 91, "gift-code", OwnerId, false, false), Times.Once);

        // Now boost is claimed -> other admins see UsedGiftSlug and UserId = FriendId!
        var claimedDoc = await mongo.Database.GetCollection<BsonDocument>(BoostSlotHelper.CollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("UsedGiftSlug", slug)).FirstAsync();
        var claimedBoost = BoostDocumentReader.Parse(claimedDoc);
        claimedBoost.ToTBoost(AdminId).UsedGiftSlug.ShouldBe(slug);
        claimedBoost.ToTBoost(AdminId).UserId.ShouldBe(FriendId);

        // Verify EnsureSubscriptionSlotsAsync does NOT backfill 4 duplicate personal boost slots
        // when a user became Premium via a channel-backed gift code (GrantBoostSlots=false).
        var realSubUser = MockUser(FriendId, premium: false);
        var realUserApp = new Mock<IUserAppService>();
        realUserApp.Setup(x => x.GetAsync(It.IsAny<long>())).ReturnsAsync(realSubUser);
        realUserApp.Setup(x => x.GetAsync(It.IsAny<long?>())).ReturnsAsync(MockUser(FriendId, premium: true));

        var realSubService = new PremiumSubscriptionService(
            mongo.Database,
            Mock.Of<ICommandBus>(),
            realUserApp.Object,
            NullLogger<PremiumSubscriptionService>.Instance,
            boostService);
        await realSubService.GrantAsync(FriendId, 91, "gift-code", OwnerId, gift: false, grantBoostSlots: false);

        var boostServiceWithUser = new BoostService(
            mongo.Database,
            realUserApp.Object,
            channelApp.Object,
            Mock.Of<ICommandBus>(),
            Mock.Of<IQueryProcessor>(),
            Mock.Of<IBoostLevelCalculator>(),
            Mock.Of<IChannelBoostLevelCache>(),
            Mock.Of<IChatConverterService>(),
            Mock.Of<IUserConverterService>(),
            Mock.Of<MyTelegram.Messenger.Services.Bots.IBotUpdatesSender>(),
            Mock.Of<IEventBus>(),
            Mock.Of<IOptionsMonitor<MyTelegramMessengerServerOptions>>(m => m.CurrentValue == new MyTelegramMessengerServerOptions()),
            NullLogger<BoostService>.Instance);
        await boostServiceWithUser.EnsureSubscriptionSlotsAsync(FriendId);
        (await boostServiceWithUser.GetUserActiveSlotsAsync(FriendId)).ShouldBeEmpty();

        // Second redemption throws GIFT_SLUG_EXPIRED.
        (await Should.ThrowAsync<RpcException>(() => InvokeCoreAsync(applyHandler, MemberB, new RequestApplyGiftCode { Slug = slug })))
            .RpcError.Message.ShouldBe("GIFT_SLUG_EXPIRED");
    }

    [RequiresMongoDbFact]
    public async Task GetGiveawayInfo_handles_members_admins_countries_join_date_forwarded_and_stars_results()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var startDate = now - 300;

        await mongo.Database.GetCollection<BsonDocument>("giveaways").InsertOneAsync(new BsonDocument
        {
            ["_id"] = "gw-info-1",
            ["ChannelId"] = MainChannelId,
            ["MsgId"] = 55,
            ["Type"] = "stars",
            ["Status"] = "active",
            ["Winners"] = 5,
            ["Stars"] = 1000L,
            ["PerUserStars"] = 200L,
            ["StartDate"] = startDate,
            ["UntilDate"] = now + 3600,
            ["OnlyNewSubscribers"] = true,
            ["AdditionalChannels"] = new BsonArray { ExtraChannelId },
            ["CountriesIso2"] = new BsonArray { "RU" }
        });

        var memberCol = mongo.Database.GetCollection<BsonDocument>("eventflow-channelmemberreadmodel");
        // Notice AdminRights = 0 exists on EVERY member document in MyTelegram (the old code broke on Exists("AdminRights"))!
        await memberCol.InsertManyAsync([
            new BsonDocument { ["ChannelId"] = MainChannelId, ["UserId"] = MemberA, ["Date"] = startDate + 10, ["AdminRights"] = 0, ["Left"] = false, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = ExtraChannelId, ["UserId"] = MemberA, ["Date"] = startDate + 20, ["AdminRights"] = 0, ["Left"] = false, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = MainChannelId, ["UserId"] = MemberOld, ["Date"] = startDate - 500, ["AdminRights"] = 0, ["Left"] = false, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = ExtraChannelId, ["UserId"] = MemberOld, ["Date"] = startDate + 10, ["AdminRights"] = 0, ["Left"] = false, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = MainChannelId, ["UserId"] = MemberLeft, ["Date"] = startDate + 10, ["AdminRights"] = 0, ["Left"] = true, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = MainChannelId, ["UserId"] = MemberUs, ["Date"] = startDate + 10, ["AdminRights"] = 0, ["Left"] = false, ["Kicked"] = false }
        ]);

        var mainCh = MockChannel(MainChannelId, creatorId: OwnerId);
        var extraCh = MockChannel(ExtraChannelId, creatorId: OwnerId, admins: (AdminId, true));
        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(x => x.GetAsync((long?)MainChannelId)).ReturnsAsync(mainCh);
        channelApp.Setup(x => x.GetListAsync(It.IsAny<IEnumerable<long>>())).ReturnsAsync([mainCh, extraCh]);

        var userApp = new Mock<IUserAppService>();
        userApp.Setup(x => x.GetAsync(MemberA)).ReturnsAsync(MockUser(MemberA, "79161234567"));
        userApp.Setup(x => x.GetAsync(MemberOld)).ReturnsAsync(MockUser(MemberOld, "79161234568"));
        userApp.Setup(x => x.GetAsync(MemberLeft)).ReturnsAsync(MockUser(MemberLeft, "79161234569"));
        userApp.Setup(x => x.GetAsync(MemberUs)).ReturnsAsync(MockUser(MemberUs, "14155550100"));
        userApp.Setup(x => x.GetAsync(AdminId)).ReturnsAsync(MockUser(AdminId, "79161234560"));

        // Forwarded message inside MemberA's personal chat (msg_id = 900) pointing to MainChannelId post 55.
        var forwardedMsg = new Mock<IMessageReadModel>();
        forwardedMsg.SetupGet(x => x.Media2).Returns(new TMessageMediaGiveaway
        {
            Channels = [MainChannelId, ExtraChannelId],
            Quantity = 5,
            Stars = 1000,
            UntilDate = now + 3600
        });
        forwardedMsg.SetupGet(x => x.FwdHeader).Returns(new MessageFwdHeader
        {
            FromId = new Peer(PeerType.Channel, MainChannelId),
            ChannelPost = 55
        });

        var qp = new Mock<IQueryProcessor>(MockBehavior.Loose);
        qp.Setup(x => x.ProcessAsync(It.Is<GetMessageByIdQuery>(q => q.Id == MessageId.Create(MemberA, 900).Value), It.IsAny<CancellationToken>()))
            .ReturnsAsync(forwardedMsg.Object);

        var handler = new GetGiveawayInfoHandler(
            mongo.Database,
            new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            qp.Object,
            channelApp.Object,
            userApp.Object,
            new CountryHelper(),
            Mock.Of<IBoostService>());

        var peer = new TInputPeerChannel { ChannelId = MainChannelId };

        // 1. Eligible new RU subscriber in both channels -> Participating = true (NOT misflagged as admin!).
        var infoA = (TGiveawayInfo)(await InvokeCoreAsync(handler, MemberA, new RequestGetGiveawayInfo { Peer = peer, MsgId = 55 }))!;
        infoA.Participating.ShouldBeTrue();
        infoA.AdminDisallowedChatId.ShouldBeNull();
        infoA.DisallowedCountry.ShouldBeNull();
        infoA.JoinedTooEarlyDate.ShouldBeNull();

        // 2. Forwarded giveaway message in PM resolves the exact same giveaway!
        var infoForwarded = (TGiveawayInfo)(await InvokeCoreAsync(handler, MemberA,
            new RequestGetGiveawayInfo { Peer = new TInputPeerUser { UserId = FriendId }, MsgId = 900 }))!;
        infoForwarded.Participating.ShouldBeTrue();

        // 3. Admin of additional channel -> AdminDisallowedChatId = ExtraChannelId.
        var infoAdmin = (TGiveawayInfo)(await InvokeCoreAsync(handler, AdminId, new RequestGetGiveawayInfo { Peer = peer, MsgId = 55 }))!;
        infoAdmin.Participating.ShouldBeFalse();
        infoAdmin.AdminDisallowedChatId.ShouldBe(ExtraChannelId);

        // 4. US phone user -> DisallowedCountry = "US".
        var infoUs = (TGiveawayInfo)(await InvokeCoreAsync(handler, MemberUs, new RequestGetGiveawayInfo { Peer = peer, MsgId = 55 }))!;
        infoUs.Participating.ShouldBeFalse();
        infoUs.DisallowedCountry.ShouldBe("US");

        // 5. Early subscriber -> JoinedTooEarlyDate = startDate - 500.
        var infoOld = (TGiveawayInfo)(await InvokeCoreAsync(handler, MemberOld, new RequestGetGiveawayInfo { Peer = peer, MsgId = 55 }))!;
        infoOld.Participating.ShouldBeFalse();
        infoOld.JoinedTooEarlyDate.ShouldBe(startDate - 500);

        // 6. Left member -> Participating = false.
        var infoLeft = (TGiveawayInfo)(await InvokeCoreAsync(handler, MemberLeft, new RequestGetGiveawayInfo { Peer = peer, MsgId = 55 }))!;
        infoLeft.Participating.ShouldBeFalse();

        // 7. Finished Stars giveaway -> winner receives PerUserStars (200), NOT total pool (1000)!
        await mongo.Database.GetCollection<BsonDocument>("giveaways").UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", "gw-info-1"),
            Builders<BsonDocument>.Update
                .Set("Status", "finished")
                .Set("FinishedAt", now)
                .Set("WinnerUserIds", new BsonArray { MemberA }));

        var resA = (TGiveawayInfoResults)(await InvokeCoreAsync(handler, MemberA, new RequestGetGiveawayInfo { Peer = peer, MsgId = 55 }))!;
        resA.Winner.ShouldBeTrue();
        resA.StarsPrize.ShouldBe(200L);
        resA.WinnersCount.ShouldBe(1);
        resA.FinishDate.ShouldBe(now);
    }

    [RequiresMongoDbFact]
    public async Task GiveawayCompletionProcessor_completes_objectId_stars_giveaway_credits_per_user_and_refunds_unclaimed()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var startDate = now - 600;
        var objectId = ObjectId.GenerateNewId();

        // Prepaid ObjectId Stars giveaway: 1000⭐ / 5 winners (200⭐ each), RU only, OnlyNewSubscribers, WinnersAreVisible.
        await mongo.Database.GetCollection<BsonDocument>("giveaways").InsertOneAsync(new BsonDocument
        {
            ["_id"] = objectId,
            ["GiveawayId"] = 888001L,
            ["ChannelId"] = MainChannelId,
            ["MsgId"] = 42,
            ["Type"] = "stars",
            ["Status"] = "active",
            ["Winners"] = 5,
            ["Stars"] = 1000L,
            ["PerUserStars"] = 200L,
            ["Boosts"] = 2,
            ["StartDate"] = startDate,
            ["UntilDate"] = now - 10,
            ["OnlyNewSubscribers"] = true,
            ["WinnersAreVisible"] = true,
            ["PrizeDescription"] = "VIP Badge",
            ["AdditionalChannels"] = new BsonArray { ExtraChannelId },
            ["CountriesIso2"] = new BsonArray { "RU" },
            ["CreatedBy"] = OwnerId,
            ["PurchasedBy"] = OwnerId
        });

        var memberCol = mongo.Database.GetCollection<BsonDocument>("eventflow-channelmemberreadmodel");
        await memberCol.InsertManyAsync([
            // Eligible #1 and #2: new RU subscribers in both channels
            new BsonDocument { ["ChannelId"] = MainChannelId, ["UserId"] = MemberA, ["Date"] = startDate + 10, ["Left"] = false, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = ExtraChannelId, ["UserId"] = MemberA, ["Date"] = startDate + 10, ["Left"] = false, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = MainChannelId, ["UserId"] = MemberB, ["Date"] = startDate + 20, ["Left"] = false, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = ExtraChannelId, ["UserId"] = MemberB, ["Date"] = startDate + 20, ["Left"] = false, ["Kicked"] = false },
            // Disqualified: Owner, ExtraChannel Admin, US user, Early subscriber, Left user, Bot, Deleted user
            new BsonDocument { ["ChannelId"] = MainChannelId, ["UserId"] = OwnerId, ["Date"] = startDate + 10, ["Left"] = false, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = ExtraChannelId, ["UserId"] = OwnerId, ["Date"] = startDate + 10, ["Left"] = false, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = MainChannelId, ["UserId"] = AdminId, ["Date"] = startDate + 10, ["Left"] = false, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = ExtraChannelId, ["UserId"] = AdminId, ["Date"] = startDate + 10, ["Left"] = false, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = MainChannelId, ["UserId"] = MemberUs, ["Date"] = startDate + 10, ["Left"] = false, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = ExtraChannelId, ["UserId"] = MemberUs, ["Date"] = startDate + 10, ["Left"] = false, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = MainChannelId, ["UserId"] = MemberOld, ["Date"] = startDate - 50, ["Left"] = false, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = ExtraChannelId, ["UserId"] = MemberOld, ["Date"] = startDate + 10, ["Left"] = false, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = MainChannelId, ["UserId"] = MemberLeft, ["Date"] = startDate + 10, ["Left"] = true, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = MainChannelId, ["UserId"] = BotUser, ["Date"] = startDate + 10, ["Left"] = false, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = ExtraChannelId, ["UserId"] = BotUser, ["Date"] = startDate + 10, ["Left"] = false, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = MainChannelId, ["UserId"] = DeletedUser, ["Date"] = startDate + 10, ["Left"] = false, ["Kicked"] = false },
            new BsonDocument { ["ChannelId"] = ExtraChannelId, ["UserId"] = DeletedUser, ["Date"] = startDate + 10, ["Left"] = false, ["Kicked"] = false }
        ]);

        var userCol = mongo.Database.GetCollection<BsonDocument>("eventflow-userreadmodel");
        await userCol.InsertManyAsync([
            new BsonDocument { ["UserId"] = MemberA, ["PhoneNumber"] = "79161234567", ["Bot"] = false, ["IsDeleted"] = false },
            new BsonDocument { ["UserId"] = MemberB, ["PhoneNumber"] = "79161234568", ["Bot"] = false, ["IsDeleted"] = false },
            new BsonDocument { ["UserId"] = MemberUs, ["PhoneNumber"] = "14155550100", ["Bot"] = false, ["IsDeleted"] = false },
            new BsonDocument { ["UserId"] = BotUser, ["PhoneNumber"] = "", ["Bot"] = true, ["IsDeleted"] = false },
            new BsonDocument { ["UserId"] = DeletedUser, ["PhoneNumber"] = "79161234569", ["Bot"] = false, ["IsDeleted"] = true }
        ]);

        var sentMessages = new List<SendMessageInput>();
        var messageApp = new Mock<IMessageAppService>();
        messageApp.Setup(x => x.SendMessageAsync(It.IsAny<List<SendMessageInput>>()))
            .Callback<List<SendMessageInput>>(list => sentMessages.AddRange(list))
            .Returns(Task.CompletedTask);

        var idGen = new Mock<IIdGenerator>();
        idGen.Setup(x => x.NextIdAsync(IdType.MessageId, MainChannelId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(99);

        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(x => x.GetListAsync(It.IsAny<IEnumerable<long>>()))
            .ReturnsAsync([MockChannel(MainChannelId, creatorId: OwnerId), MockChannel(ExtraChannelId, creatorId: OwnerId, admins: (AdminId, true))]);

        var boostService = new Mock<IBoostService>(MockBehavior.Loose);
        var processor = new GiveawayCompletionProcessor(
            mongo.Database,
            messageApp.Object,
            idGen.Object,
            boostService.Object,
            channelApp.Object,
            new CountryHelper(),
            new AppConfigHelper(),
            Mock.Of<IObjectMessageSender>(),
            NullLogger<GiveawayCompletionProcessor>.Instance);

        var completedCount = await processor.ProcessDueGiveawaysAsync();
        completedCount.ShouldBe(1);

        // Each of the 2 eligible winners received EXACTLY 200 Stars (NOT 1000!).
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, MemberA)).ShouldBe(200L);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, MemberB)).ShouldBe(200L);

        // Creator refunded remaining 600 Stars (1000 - 2*200).
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, OwnerId)).ShouldBe(600L);

        // Verify TDLib starsTransaction shape: Gift=false, Title=null, GiveawayPostId=42.
        var txs = await mongo.Database.GetCollection<StarsTransactionDocument>("star-transactions")
            .Find(Builders<StarsTransactionDocument>.Filter.Empty).ToListAsync();
        txs.Count.ShouldBe(3);
        var winnerTx = txs.Single(t => t.UserId == MemberA);
        winnerTx.Amount.ShouldBe(200L);
        winnerTx.Gift.ShouldBeFalse();
        winnerTx.Title.ShouldBeNull();
        winnerTx.PeerChannelId.ShouldBe(MainChannelId);
        winnerTx.GiveawayPostId.ShouldBe(42);

        var refundTx = txs.Single(t => t.UserId == OwnerId);
        refundTx.Amount.ShouldBe(600L);
        refundTx.Refund.ShouldBeTrue();
        refundTx.GiveawayPostId.ShouldBe(42);

        // Verify TMessageActionPrizeStars messages have real TransactionId and Unclaimed flag.
        var winnerPrizeMsg = sentMessages.Single(m => m.ToPeer.PeerId == MemberA);
        var winnerPrizeAction = winnerPrizeMsg.MessageAction.ShouldBeOfType<TMessageActionPrizeStars>();
        winnerPrizeAction.Stars.ShouldBe(200L);
        winnerPrizeAction.Unclaimed.ShouldBeFalse();
        winnerPrizeAction.TransactionId.ShouldBe(winnerTx.TransactionId);
        winnerPrizeAction.GiveawayMsgId.ShouldBe(42);

        var refundPrizeMsg = sentMessages.Single(m => m.ToPeer.PeerId == OwnerId);
        var refundPrizeAction = refundPrizeMsg.MessageAction.ShouldBeOfType<TMessageActionPrizeStars>();
        refundPrizeAction.Stars.ShouldBe(600L);
        refundPrizeAction.Unclaimed.ShouldBeTrue();
        refundPrizeAction.TransactionId.ShouldBe(refundTx.TransactionId);

        // Verify public results message published to channel.
        var resultsMsg = sentMessages.Single(m => m.ToPeer.PeerId == MainChannelId);
        var resultsMedia = resultsMsg.Media.ShouldBeOfType<TMessageMediaGiveawayResults>();
        resultsMedia.LaunchMsgId.ShouldBe(42);
        resultsMedia.WinnersCount.ShouldBe(2);
        resultsMedia.UnclaimedCount.ShouldBe(3);
        resultsMedia.Stars.ShouldBe(1000L);
        resultsMedia.Months.ShouldBeNull();
        resultsMedia.PrizeDescription.ShouldBe("VIP Badge");
        resultsMedia.Winners.OrderBy(x => x).ShouldBe([MemberA, MemberB]);

        // Second run must be a no-op (already finished).
        (await processor.ProcessDueGiveawaysAsync()).ShouldBe(0);
    }

    [RequiresMongoDbFact]
    public async Task GiveawayCompletionProcessor_premium_unclaimed_codes_and_hidden_or_zero_winners_action()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Case 1: 3 planned winners, 1 eligible user, WinnersAreVisible = false (hidden winners).
        await mongo.Database.GetCollection<BsonDocument>("giveaways").InsertOneAsync(new BsonDocument
        {
            ["_id"] = "gw-prem-hidden",
            ["ChannelId"] = SupergroupId,
            ["MsgId"] = 70,
            ["Type"] = "premium",
            ["Status"] = "active",
            ["Winners"] = 3,
            ["Months"] = 6,
            ["StartDate"] = now - 500,
            ["UntilDate"] = now - 10,
            ["OnlyNewSubscribers"] = false,
            ["WinnersAreVisible"] = false,
            ["CreatedBy"] = OwnerId
        });

        await mongo.Database.GetCollection<BsonDocument>("eventflow-channelmemberreadmodel").InsertOneAsync(
            new BsonDocument { ["ChannelId"] = SupergroupId, ["UserId"] = MemberA, ["Date"] = now - 200, ["Left"] = false, ["Kicked"] = false });
        await mongo.Database.GetCollection<BsonDocument>("eventflow-userreadmodel").InsertOneAsync(
            new BsonDocument { ["UserId"] = MemberA, ["PhoneNumber"] = "79161234567", ["Bot"] = false, ["IsDeleted"] = false });

        var sentMessages = new List<SendMessageInput>();
        var messageApp = new Mock<IMessageAppService>();
        messageApp.Setup(x => x.SendMessageAsync(It.IsAny<List<SendMessageInput>>()))
            .Callback<List<SendMessageInput>>(list => sentMessages.AddRange(list))
            .Returns(Task.CompletedTask);

        var idGen = new Mock<IIdGenerator>();
        idGen.Setup(x => x.NextIdAsync(IdType.MessageId, SupergroupId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(75);

        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(x => x.GetListAsync(It.IsAny<IEnumerable<long>>()))
            .ReturnsAsync([MockChannel(SupergroupId, creatorId: OwnerId, broadcast: false)]);

        var boostService = new Mock<IBoostService>(MockBehavior.Loose);
        var processor = new GiveawayCompletionProcessor(
            mongo.Database,
            messageApp.Object,
            idGen.Object,
            boostService.Object,
            channelApp.Object,
            new CountryHelper(),
            new AppConfigHelper(),
            Mock.Of<IObjectMessageSender>(),
            NullLogger<GiveawayCompletionProcessor>.Instance);

        (await processor.ProcessDueGiveawaysAsync()).ShouldBe(1);

        // 1 winner gift code sent to MemberA, 2 unclaimed gift codes sent to OwnerId.
        var winnerCodeMsg = sentMessages.Single(m => m.ToPeer.PeerId == MemberA);
        winnerCodeMsg.MessageAction.ShouldBeOfType<TMessageActionGiftCode>().Unclaimed.ShouldBeFalse();

        var unclaimedMsgs = sentMessages.Where(m => m.ToPeer.PeerId == OwnerId).ToList();
        unclaimedMsgs.Count.ShouldBe(2);
        unclaimedMsgs.ShouldAllBe(m =>
            m.MessageAction is TMessageActionGiftCode &&
            ((TMessageActionGiftCode)m.MessageAction).ViaGiveaway &&
            ((TMessageActionGiftCode)m.MessageAction).Unclaimed);

        // Channel receives TMessageActionGiveawayResults replying to launchMsgId 70, sent as Supergroup itself.
        var channelMsg = sentMessages.Single(m => m.ToPeer.PeerId == SupergroupId);
        channelMsg.SendAs.ShouldBe(new Peer(PeerType.Channel, SupergroupId));
        var reply = channelMsg.InputReplyTo.ShouldBeOfType<TInputReplyToMessage>();
        reply.ReplyToMsgId.ShouldBe(70);
        var resAction = channelMsg.MessageAction.ShouldBeOfType<TMessageActionGiveawayResults>();
        resAction.Stars.ShouldBeFalse();
        resAction.WinnersCount.ShouldBe(1);
        resAction.UnclaimedCount.ShouldBe(2);

        boostService.Verify(x => x.FinalizeGiveawayBoostsAsync(
            "gw-prem-hidden",
            SupergroupId,
            70,
            It.Is<IReadOnlyList<(long, string?, bool)>>(r => r.Count == 3 && r.Count(e => !e.Item3) == 1 && r.Count(e => e.Item3) == 2),
            4,
            It.IsAny<int>(),
            null,
            OwnerId,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void MessagePeerReferences_recognizes_giveaway_channels_winners_and_boost_peers()
    {
        var giveawayMsg = new Mock<IMessageReadModel>();
        giveawayMsg.SetupGet(x => x.Media2).Returns(new TMessageMediaGiveaway
        {
            Channels = [MainChannelId, ExtraChannelId],
            Quantity = 2,
            Months = 3,
            UntilDate = 100
        });
        MessagePeerReferences.ReferencesChannel(giveawayMsg.Object, ExtraChannelId).ShouldBeTrue();

        var resultsMsg = new Mock<IMessageReadModel>();
        resultsMsg.SetupGet(x => x.Media2).Returns(new TMessageMediaGiveawayResults
        {
            ChannelId = MainChannelId,
            LaunchMsgId = 10,
            WinnersCount = 1,
            Winners = [MemberA],
            UntilDate = 200
        });
        MessagePeerReferences.ReferencesChannel(resultsMsg.Object, MainChannelId).ShouldBeTrue();
        MessagePeerReferences.ReferencesUser(resultsMsg.Object, MemberA).ShouldBeTrue();

        var giftCodeMsg = new Mock<IMessageReadModel>();
        giftCodeMsg.SetupGet(x => x.MessageAction).Returns(new TMessageActionGiftCode
        {
            BoostPeer = new TPeerChannel { ChannelId = MainChannelId },
            Days = 91,
            Slug = "abc"
        });
        MessagePeerReferences.ReferencesChannel(giftCodeMsg.Object, MainChannelId).ShouldBeTrue();

        var prizeStarsMsg = new Mock<IMessageReadModel>();
        prizeStarsMsg.SetupGet(x => x.MessageAction).Returns(new TMessageActionPrizeStars
        {
            BoostPeer = new TPeerChannel { ChannelId = ExtraChannelId },
            Stars = 200,
            TransactionId = "tx1",
            GiveawayMsgId = 10
        });
        MessagePeerReferences.ReferencesChannel(prizeStarsMsg.Object, ExtraChannelId).ShouldBeTrue();
    }

    [RequiresMongoDbFact]
    public async Task LaunchPremiumGiveaway_deduplicates_by_random_id()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sentMessages = new List<SendMessageInput>();
        var messageApp = new Mock<IMessageAppService>();
        messageApp.Setup(x => x.SendMessageAsync(It.IsAny<List<SendMessageInput>>()))
            .Callback<List<SendMessageInput>>(list => sentMessages.AddRange(list))
            .Returns(Task.CompletedTask);

        var nextId = 200;
        var idGen = new Mock<IIdGenerator>();
        idGen.Setup(x => x.NextIdAsync(IdType.MessageId, MainChannelId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => nextId++);

        var boostService = new Mock<IBoostService>(MockBehavior.Loose);
        var service = new GiveawayService(
            mongo.Database,
            messageApp.Object,
            idGen.Object,
            boostService.Object,
            new AppConfigHelper(),
            NullLogger<GiveawayService>.Instance);

        var validated = new ValidatedPremiumGiveaway(
            BoostChannel: MockChannel(MainChannelId, creatorId: OwnerId),
            AdditionalChannelIds: [],
            CountriesIso2: [],
            UntilDate: now + 3600,
            OnlyNewSubscribers: false,
            WinnersAreVisible: true,
            PrizeDescription: null,
            RandomId: 123456789L,
            Winners: 2,
            Months: 3,
            Currency: "RUB",
            Amount: 209900);

        var first = await service.LaunchPremiumGiveawayAsync(RequestInput(OwnerId), validated);
        var second = await service.LaunchPremiumGiveawayAsync(RequestInput(OwnerId), validated);

        first.AlreadyLaunched.ShouldBeFalse();
        second.AlreadyLaunched.ShouldBeTrue();
        second.LaunchMsgId.ShouldBe(first.LaunchMsgId);
        sentMessages.Count.ShouldBe(2); // Only sent once (launch action + media)
        boostService.Verify(x => x.RecordGiveawayBoostsAsync(
            It.IsAny<string>(), MainChannelId, first.LaunchMsgId, 2, 4, It.IsAny<int>(), null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [RequiresMongoDbTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task GiveawayCompletionProcessor_zero_eligible_refunds_at_most_once(bool deleted, bool failPost)
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        await mongo.Database.GetCollection<BsonDocument>("giveaways").InsertOneAsync(new BsonDocument
        {
            ["_id"] = "gw-zero-stars",
            ["ChannelId"] = MainChannelId,
            ["MsgId"] = 88,
            ["Type"] = "stars",
            ["Status"] = "active",
            ["Winners"] = 3,
            ["Stars"] = 500L,
            ["PerUserStars"] = 167L,
            ["Boosts"] = 1,
            ["StartDate"] = now - 500,
            ["UntilDate"] = now - 10,
            ["OnlyNewSubscribers"] = false,
            ["WinnersAreVisible"] = true,
            ["CreatedBy"] = OwnerId
        });

        var sentMessages = new List<SendMessageInput>();
        var messageApp = new Mock<IMessageAppService>();
        messageApp.Setup(x => x.SendMessageAsync(It.IsAny<List<SendMessageInput>>()))
            .Callback<List<SendMessageInput>>(list => sentMessages.AddRange(list))
            .Returns(Task.CompletedTask);

        var idGen = new Mock<IIdGenerator>();
        idGen.Setup(x => x.NextIdAsync(IdType.MessageId, MainChannelId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(89);

        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(x => x.GetListAsync(It.IsAny<IEnumerable<long>>()))
            .ReturnsAsync([MockChannel(MainChannelId, creatorId: OwnerId)]);

        var processor = new GiveawayCompletionProcessor(
            mongo.Database,
            messageApp.Object,
            idGen.Object,
            Mock.Of<IBoostService>(),
            channelApp.Object,
            new CountryHelper(),
            new AppConfigHelper(),
            Mock.Of<IObjectMessageSender>(),
            NullLogger<GiveawayCompletionProcessor>.Instance);

        if (deleted)
        {
            channelApp.Setup(x => x.GetListAsync(It.IsAny<IEnumerable<long>>())).ReturnsAsync([]);
            (await processor.ProcessDueGiveawaysAsync()).ShouldBe(0);
            (await processor.ProcessDueGiveawaysAsync()).ShouldBe(0);
            (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, OwnerId)).ShouldBe(0L);
            sentMessages.ShouldBeEmpty();
            return;
        }

        if (failPost)
        {
            messageApp.Setup(x => x.SendMessageAsync(It.Is<List<SendMessageInput>>(
                    list => list.Any(m => m.ToPeer.PeerId == MainChannelId))))
                .Returns(Task.FromException(new InvalidOperationException("post failed")));
            await Should.ThrowAsync<InvalidOperationException>(() => processor.ProcessDueGiveawaysAsync());
            (await processor.ProcessDueGiveawaysAsync()).ShouldBe(0);
            (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, OwnerId)).ShouldBe(500L);
            return;
        }

        (await processor.ProcessDueGiveawaysAsync()).ShouldBe(1);

        // Full 500 Stars refunded to creator.
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, OwnerId)).ShouldBe(500L);
        sentMessages.Single(m => m.ToPeer.PeerId == OwnerId)
            .MessageAction.ShouldBeOfType<TMessageActionPrizeStars>().Unclaimed.ShouldBeTrue();

        // Channel gets TMessageActionGiveawayResults(WinnersCount=0, UnclaimedCount=3, Stars=true) replying to 88.
        var channelMsg = sentMessages.Single(m => m.ToPeer.PeerId == MainChannelId);
        channelMsg.InputReplyTo.ShouldBeOfType<TInputReplyToMessage>().ReplyToMsgId.ShouldBe(88);
        var resAction = channelMsg.MessageAction.ShouldBeOfType<TMessageActionGiveawayResults>();
        resAction.Stars.ShouldBeTrue();
        resAction.WinnersCount.ShouldBe(0);
        resAction.UnclaimedCount.ShouldBe(3);
    }
}
