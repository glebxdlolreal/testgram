using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Converters.Services.Interfaces;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Help;
using MyTelegram.Messenger.Handlers.LatestLayer.Updates;
using MyTelegram.Messenger.Handlers.LatestLayer.Users;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Help;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.PaidMessages;
using MyTelegram.Messenger.Services.Pts;
using MyTelegram.Messenger.Services.SecretChat;
using MyTelegram.Messenger.Services.StarsSubscriptions;
using MyTelegram.Messenger.Tests.SecretChat;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Messenger.Tests.TestDoubles;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Help;
using MyTelegram.Schema.Updates;
using MyTelegram.Schema.Users;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Help;

public class Track3HelpUsersUpdatesTests
{
    private const long UserId = 2_200_001;
    private const long SupportUserId = 2_200_999;
    private const long TargetUserId = 2_200_002;
    private const long BotUserId = 2_200_010;
    private const long ChannelId = 800_000_200_001;

    private static IRequestInput CreateInput(long userId = UserId, string clientIp = "203.0.113.10", long permAuthKeyId = 555)
    {
        var input = new Mock<IRequestInput>(MockBehavior.Loose);
        input.SetupGet(x => x.UserId).Returns(userId);
        input.SetupGet(x => x.ClientIp).Returns(clientIp);
        input.SetupGet(x => x.PermAuthKeyId).Returns(permAuthKeyId);
        input.SetupGet(x => x.AccessHashKeyId).Returns(permAuthKeyId);
        input.SetupGet(x => x.ReqMsgId).Returns(777);
        input.SetupGet(x => x.Layer).Returns(237);
        return input.Object;
    }

    private static IOptionsMonitor<T> MonitorOf<T>(T value) where T : class
    {
        var mock = new Mock<IOptionsMonitor<T>>();
        mock.SetupGet(m => m.CurrentValue).Returns(value);
        return mock.Object;
    }

    private static async Task<TResult> InvokeAsync<TRequest, TResult>(
        IObjectHandler handler,
        IRequestInput input,
        TRequest request)
        where TRequest : IObject
    {
        var raw = await handler.HandleAsync(input, request);
        var rpc = raw.ShouldBeOfType<TRpcResult>();
        return rpc.Result.ShouldBeOfType<TResult>();
    }

    // --- 1. help.getDeepLinkInfo ---

    [RequiresMongoDbFact]
    public async Task GetDeepLinkInfo_returns_mongo_entry_builtin_unsupported_or_empty()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await mongo.Database.GetCollection<DeepLinkInfoDocument>(GetDeepLinkInfoHandler.CollectionName)
            .InsertOneAsync(new DeepLinkInfoDocument
            {
                Id = "custom/promo",
                Path = "custom/promo",
                Message = "Special promo link",
                UpdateApp = true,
                Enabled = true
            });

        var handler = new GetDeepLinkInfoHandler(
            mongo.Database,
            MonitorOf(new HelpBrandingOptions { BrandName = "Testgram" }));

        var found = await InvokeAsync<RequestGetDeepLinkInfo, TDeepLinkInfo>(
            handler, CreateInput(), new RequestGetDeepLinkInfo { Path = "/Custom/Promo?ref=1" });
        found.Message.ShouldBe("Special promo link");
        found.UpdateApp.ShouldBeTrue();

        var unsupported = await InvokeAsync<RequestGetDeepLinkInfo, TDeepLinkInfo>(
            handler, CreateInput(), new RequestGetDeepLinkInfo { Path = "unsupported_feature" });
        unsupported.UpdateApp.ShouldBeTrue();
        unsupported.Message.ShouldContain("Testgram");

        await InvokeAsync<RequestGetDeepLinkInfo, TDeepLinkInfoEmpty>(
            handler, CreateInput(), new RequestGetDeepLinkInfo { Path = "unknown_path_xyz" });
    }

    // --- 2. help.getUserInfo & help.editUserInfo ---

    [RequiresMongoDbFact]
    public async Task GetAndEditUserInfo_enforces_support_staff_and_entity_bounds()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var normalUser = new Mock<IUserReadModel>(MockBehavior.Loose);
        normalUser.SetupGet(u => u.UserId).Returns(UserId);
        normalUser.SetupGet(u => u.Support).Returns(false);

        var supportUser = new Mock<IUserReadModel>(MockBehavior.Loose);
        supportUser.SetupGet(u => u.UserId).Returns(SupportUserId);
        supportUser.SetupGet(u => u.Support).Returns(true);
        supportUser.SetupGet(u => u.FirstName).Returns("TSF");
        supportUser.SetupGet(u => u.LastName).Returns("Agent");

        var targetUser = new Mock<IUserReadModel>(MockBehavior.Loose);
        targetUser.SetupGet(u => u.UserId).Returns(TargetUserId);

        var userApp = new Mock<IUserAppService>();
        userApp.Setup(u => u.GetAsync(It.Is<long?>(id => id == UserId))).ReturnsAsync(normalUser.Object);
        userApp.Setup(u => u.GetAsync(It.Is<long?>(id => id == SupportUserId))).ReturnsAsync(supportUser.Object);
        userApp.Setup(u => u.GetAsync(It.Is<long?>(id => id == TargetUserId))).ReturnsAsync(targetUser.Object);

        var accessHash = new Mock<IAccessHashHelper2>();
        accessHash.Setup(a => a.CheckAccessHashAsync(
                It.IsAny<IRequestWithAccessHashKeyId>(), TargetUserId, 123, AccessHashType.User))
            .Returns(Task.CompletedTask);

        var serverOpts = MonitorOf(new MyTelegramMessengerServerOptions { SupportUserId = SupportUserId.ToString() });
        var getHandler = new GetUserInfoHandler(mongo.Database, userApp.Object, accessHash.Object, serverOpts);
        var editHandler = new EditUserInfoHandler(mongo.Database, userApp.Object, accessHash.Object, serverOpts);

        // Non-support caller -> 403 USER_INVALID
        var forbidden = await Should.ThrowAsync<RpcException>(() => getHandler.HandleAsync(
            CreateInput(UserId),
            new RequestGetUserInfo { UserId = new TInputUser { UserId = TargetUserId, AccessHash = 123 } }));
        forbidden.RpcError.ErrorCode.ShouldBe(403);
        forbidden.RpcError.Message.ShouldBe("USER_INVALID");

        // Invalid entity bounds -> 400 ENTITY_BOUNDS_INVALID
        var boundsErr = await Should.ThrowAsync<RpcException>(() => editHandler.HandleAsync(
            CreateInput(SupportUserId),
            new RequestEditUserInfo
            {
                UserId = new TInputUser { UserId = TargetUserId, AccessHash = 123 },
                Message = "Hello",
                Entities = [new TMessageEntityBold { Offset = 2, Length = 10 }]
            }));
        boundsErr.RpcError.ErrorCode.ShouldBe(400);
        boundsErr.RpcError.Message.ShouldBe("ENTITY_BOUNDS_INVALID");

        // Valid edit persists and GetUserInfo returns it
        var edited = await InvokeAsync<RequestEditUserInfo, TUserInfo>(
            editHandler,
            CreateInput(SupportUserId),
            new RequestEditUserInfo
            {
                UserId = new TInputUser { UserId = TargetUserId, AccessHash = 123 },
                Message = "Verified VIP",
                Entities = [new TMessageEntityBold { Offset = 0, Length = 8 }]
            });
        edited.Message.ShouldBe("Verified VIP");
        edited.Author.ShouldBe("TSF Agent");

        var fetched = await InvokeAsync<RequestGetUserInfo, TUserInfo>(
            getHandler,
            CreateInput(SupportUserId),
            new RequestGetUserInfo { UserId = new TInputUser { UserId = TargetUserId, AccessHash = 123 } });
        fetched.Message.ShouldBe("Verified VIP");
        fetched.Entities.ShouldHaveSingleItem().ShouldBeOfType<TMessageEntityBold>();
    }

    // --- 3. Terms of Service persistence ---

    [RequiresMongoDbFact]
    public async Task TermsOfService_persists_acceptance_and_hides_update_until_version_bumps()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var tosOpts = new TermsOfServiceOptions { Enabled = true, TermsVersion = 1, Text = "Be kind." };
        var tosMonitor = MonitorOf(tosOpts);

        var getHandler = new GetTermsOfServiceUpdateHandler(mongo.Database, tosMonitor);
        var acceptHandler = new AcceptTermsOfServiceHandler(mongo.Database, tosMonitor);

        // Before acceptance -> TTermsOfServiceUpdate
        var update = await InvokeAsync<RequestGetTermsOfServiceUpdate, TTermsOfServiceUpdate>(
            getHandler, CreateInput(UserId), new RequestGetTermsOfServiceUpdate());
        update.TermsOfService.Text.ShouldBe("Be kind.");

        // Invalid JSON -> DATA_JSON_INVALID
        var badJson = await Should.ThrowAsync<RpcException>(() => acceptHandler.HandleAsync(
            CreateInput(UserId), new RequestAcceptTermsOfService { Id = new TDataJSON { Data = "not-json" } }));
        badJson.RpcError.Message.ShouldBe("DATA_JSON_INVALID");

        // Accept current ToS
        await InvokeAsync<RequestAcceptTermsOfService, TBoolTrue>(
            acceptHandler, CreateInput(UserId), new RequestAcceptTermsOfService { Id = update.TermsOfService.Id });

        // After acceptance -> TTermsOfServiceUpdateEmpty
        await InvokeAsync<RequestGetTermsOfServiceUpdate, TTermsOfServiceUpdateEmpty>(
            getHandler, CreateInput(UserId), new RequestGetTermsOfServiceUpdate());

        // Bump version -> update appears again
        tosOpts.TermsVersion = 2;
        var v2 = await InvokeAsync<RequestGetTermsOfServiceUpdate, TTermsOfServiceUpdate>(
            getHandler, CreateInput(UserId), new RequestGetTermsOfServiceUpdate());
        v2.TermsOfService.Id.Data.ShouldContain("\"terms_version\":2");
    }

    // --- 4. help.getNearestDc ---

    [Fact]
    public async Task GetNearestDc_resolves_real_iso2_country_from_ClientIp()
    {
        var resolver = new Mock<ISessionLocationResolver>();
        resolver.Setup(r => r.Resolve(It.Is<IDeviceReadModel>(d => d.Ip == "198.51.100.5")))
            .Returns(new SessionLocation("Germany", "Bavaria"));
        resolver.Setup(r => r.Resolve(It.Is<IDeviceReadModel>(d => d.Ip == "127.0.0.1")))
            .Returns(new SessionLocation("Local Network", ""));

        var handler = new GetNearestDcHandler(
            Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions { ThisDcId = 2 }),
            resolver.Object);

        var de = await InvokeAsync<RequestGetNearestDc, TNearestDc>(
            handler, CreateInput(clientIp: "198.51.100.5"), new RequestGetNearestDc());
        de.Country.ShouldBe("DE");
        de.NearestDc.ShouldBe(2);

        var local = await InvokeAsync<RequestGetNearestDc, TNearestDc>(
            handler, CreateInput(clientIp: "127.0.0.1"), new RequestGetNearestDc());
        local.Country.ShouldBe("ZZ");
    }

    // --- 5. help.getInviteText & help.getSupportName ---

    [Fact]
    public async Task GetInviteText_and_GetSupportName_localize_and_use_configured_brand()
    {
        var langResolver = new Mock<IUserLanguageResolver>();
        langResolver.Setup(l => l.GetLanguageAsync(UserId)).ReturnsAsync("ru");

        var branding = MonitorOf(new HelpBrandingOptions { BrandName = "AcmeChat", InviteUrl = "https://acme.example/dl" });
        var inviteHandler = new GetInviteTextHandler(langResolver.Object, branding);
        var supportHandler = new GetSupportNameHandler(langResolver.Object, branding);

        var invite = await InvokeAsync<RequestGetInviteText, TInviteText>(
            inviteHandler, CreateInput(UserId), new RequestGetInviteText());
        invite.Message.ShouldContain("AcmeChat");
        invite.Message.ShouldContain("https://acme.example/dl");
        invite.Message.ShouldNotContain("MyTelegram");

        var support = await InvokeAsync<RequestGetSupportName, TSupportName>(
            supportHandler, CreateInput(UserId), new RequestGetSupportName());
        support.Name.ShouldBe("Поддержка AcmeChat");
    }

    // --- 6. help.getRecentMeUrls ---

    [RequiresMongoDbFact]
    public async Task GetRecentMeUrls_returns_persisted_urls_with_resolved_peers()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var store = new RecentMeUrlStore(mongo.Database);
        await store.RecordAsync(new RecentMeUrlDocument
        {
            UserId = UserId,
            Referer = "ref_abc",
            Url = "t.me/alice",
            Type = "user",
            PeerId = TargetUserId,
            Date = 1_700_000_000
        });

        var userConverter = new Mock<IUserConverterService>();
        userConverter.Setup(u => u.GetUserListAsync(
                It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(),
                It.IsAny<bool>(), It.IsAny<bool>()))
            .ReturnsAsync(new List<TUser> { new TUser { Id = TargetUserId, FirstName = "Alice" } });

        var handler = new GetRecentMeUrlsHandler(
            store, mongo.Database, userConverter.Object, Mock.Of<IChatConverterService>());

        var res = await InvokeAsync<RequestGetRecentMeUrls, TRecentMeUrls>(
            handler, CreateInput(UserId), new RequestGetRecentMeUrls { Referer = "ref_abc" });

        res.Urls.ShouldHaveSingleItem().ShouldBeOfType<TRecentMeUrlUser>().UserId.ShouldBe(TargetUserId);
        res.Users.ShouldHaveSingleItem().Id.ShouldBe(TargetUserId);
    }

    // --- 7. help.hidePromoData & help.getPromoData ---

    [RequiresMongoDbFact]
    public async Task HidePromoData_persists_dismissal_and_hides_configured_promo_channel()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await mongo.Database.GetCollection<BsonDocument>("eventflow-channelreadmodel").InsertOneAsync(new BsonDocument
        {
            ["ChannelId"] = ChannelId,
            ["UserName"] = "official_news"
        });

        await mongo.Database.GetCollection<BsonDocument>(PromoDataConfig.CollectionName).InsertOneAsync(new BsonDocument
        {
            ["_id"] = "global",
            ["Enabled"] = true,
            ["ChannelUsername"] = "official_news",
            ["PsaType"] = "announcement",
            ["PsaMessage"] = "Welcome!"
        });

        var chatConverter = new Mock<IChatConverterService>();
        chatConverter.Setup(c => c.GetChannelAsync(
                It.IsAny<IRequestWithAccessHashKeyId>(), ChannelId, false, false, It.IsAny<bool>()))
            .ReturnsAsync(new TChannel { Id = ChannelId, Title = "Official News", Photo = new TChatPhotoEmpty() });

        var dismissed = new Mock<IDismissedSuggestionAppService>();
        dismissed.Setup(d => d.GetDismissedAsync(UserId)).ReturnsAsync(new HashSet<string>());
        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.GetPeer(It.IsAny<IInputPeer>(), UserId)).Returns(new Peer(PeerType.Channel, ChannelId));

        var getHandler = new GetPromoDataHandler(
            mongo.Database,
            chatConverter.Object,
            dismissed.Object,
            Mock.Of<IStarsSubscriptionSuggestionService>(),
            Mock.Of<IUserAppService>());
        var hideHandler = new HidePromoDataHandler(mongo.Database, peerHelper.Object);

        // Before dismissal -> returns promo channel
        var before = await InvokeAsync<RequestGetPromoData, TPromoData>(
            getHandler, CreateInput(UserId), new RequestGetPromoData());
        before.PsaMessage.ShouldBe("Welcome!");
        before.Peer.ShouldBeOfType<TPeerChannel>().ChannelId.ShouldBe(ChannelId);

        // Hide promo
        await InvokeAsync<RequestHidePromoData, TBoolTrue>(
            hideHandler, CreateInput(UserId), new RequestHidePromoData
            {
                Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 1 }
            });

        // After dismissal -> TPromoDataEmpty (PSA hidden!)
        await InvokeAsync<RequestGetPromoData, TPromoDataEmpty>(
            getHandler, CreateInput(UserId), new RequestGetPromoData());
    }

    [RequiresMongoDbFact]
    public async Task GetPromoData_reads_live_config_custom_suggestion_and_proxy_from_mongo()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var configs = mongo.Database.GetCollection<BsonDocument>(PromoDataConfig.CollectionName);
        await configs.InsertOneAsync(new BsonDocument
        {
            ["_id"] = "global",
            ["Enabled"] = true,
            ["ChannelId"] = ChannelId,
            ["PsaType"] = "announcement",
            ["PsaMessage"] = "From Mongo",
            ["ExpiresSeconds"] = 120,
            ["PendingSuggestions"] = new BsonArray { "SETUP_PASSWORD", "VALIDATE_PHONE_NUMBER", "BIRTHDAY_CONTACTS_TODAY" },
            ["CustomPendingSuggestion"] = new BsonDocument
            {
                ["Suggestion"] = "CUSTOM",
                ["Title"] = new BsonDocument { ["Text"] = "Learn more" },
                ["Description"] = new BsonDocument { ["Text"] = "Open details" },
                ["Url"] = "https://example.org/help"
            }
        });
        var chatConverter = new Mock<IChatConverterService>();
        chatConverter.Setup(c => c.GetChannelAsync(
                It.IsAny<IRequestWithAccessHashKeyId>(), ChannelId, false, false, It.IsAny<bool>()))
            .ReturnsAsync(new TChannel { Id = ChannelId, Title = "Official News", Photo = new TChatPhotoEmpty() });
        var dismissed = new Mock<IDismissedSuggestionAppService>();
        dismissed.Setup(d => d.GetDismissedAsync(UserId))
            .ReturnsAsync(new HashSet<string> { "VALIDATE_PHONE_NUMBER", "BIRTHDAY_CONTACTS_TODAY" });
        var handler = new GetPromoDataHandler(mongo.Database, chatConverter.Object, dismissed.Object,
            Mock.Of<IStarsSubscriptionSuggestionService>(), Mock.Of<IUserAppService>());

        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var psa = await InvokeAsync<RequestGetPromoData, TPromoData>(handler, CreateInput(), new RequestGetPromoData());
        psa.PsaMessage.ShouldBe("From Mongo");
        psa.Proxy.ShouldBeFalse();
        psa.PendingSuggestions.ToArray().ShouldBe(new[] { "SETUP_PASSWORD" });
        psa.DismissedSuggestions.ShouldContain("BIRTHDAY_CONTACTS_TODAY");
        psa.DismissedSuggestions.ShouldNotContain("VALIDATE_PHONE_NUMBER");
        psa.CustomPendingSuggestion.ShouldBeOfType<TPendingSuggestion>().Title.Text.ShouldBe("Learn more");
        psa.Expires.ShouldBeInRange((int)before + 119, (int)before + 122);

        await configs.UpdateOneAsync(Builders<BsonDocument>.Filter.Eq("_id", "global"),
            Builders<BsonDocument>.Update.Set("Proxy", true).Set("PendingSuggestions", new BsonArray())
                .Set("CustomPendingSuggestion", BsonNull.Value));
        var proxy = await InvokeAsync<RequestGetPromoData, TPromoData>(handler, CreateInput(), new RequestGetPromoData());
        proxy.Proxy.ShouldBeTrue();
        proxy.PsaType.ShouldBeNull();
        proxy.PsaMessage.ShouldBeNull();
        proxy.Peer.ShouldBeOfType<TPeerChannel>().ChannelId.ShouldBe(ChannelId);

        await configs.UpdateOneAsync(Builders<BsonDocument>.Filter.Eq("_id", "global"),
            Builders<BsonDocument>.Update.Set("Enabled", false));
        var suggestionsOnly = await InvokeAsync<RequestGetPromoData, TPromoData>(handler, CreateInput(), new RequestGetPromoData());
        suggestionsOnly.Peer.ShouldBeNull();
        suggestionsOnly.DismissedSuggestions.ShouldContain("BIRTHDAY_CONTACTS_TODAY");
        suggestionsOnly.DismissedSuggestions.ShouldNotContain("VALIDATE_PHONE_NUMBER");
    }

    // --- 8. help.saveAppLog & help.setBotUpdatesStatus ---

    [RequiresMongoDbFact]
    public async Task SaveAppLog_persists_events_with_ttl_and_SetBotUpdatesStatus_enforces_bot()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var logHandler = new SaveAppLogHandler(mongo.Database);
        await InvokeAsync<RequestSaveAppLog, TBoolTrue>(logHandler, CreateInput(UserId), new RequestSaveAppLog
        {
            Events =
            [
                new TInputAppEvent
                {
                    Time = 1_700_000_000.5,
                    Type = "app_open",
                    Peer = 0,
                    Data = new TJsonString { Value = "cold_start" }
                }
            ]
        });

        var savedLogs = await mongo.Database.GetCollection<AppLogDocument>(SaveAppLogHandler.CollectionName)
            .Find(FilterDefinition<AppLogDocument>.Empty).ToListAsync();
        var log = savedLogs.ShouldHaveSingleItem();
        log.Type.ShouldBe("app_open");
        log.ExpireAt.ShouldBeGreaterThan(DateTime.UtcNow.AddDays(29));

        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.IsBotUser(BotUserId)).Returns(true);
        peerHelper.Setup(p => p.IsBotUser(UserId)).Returns(false);

        var statusHandler = new SetBotUpdatesStatusHandler(mongo.Database, peerHelper.Object);
        var nonBotErr = await Should.ThrowAsync<RpcException>(() => statusHandler.HandleAsync(
            CreateInput(UserId), new RequestSetBotUpdatesStatus { PendingUpdatesCount = 3, Message = "lag" }));
        nonBotErr.RpcError.Message.ShouldBe("USER_BOT_REQUIRED");

        await InvokeAsync<RequestSetBotUpdatesStatus, TBoolTrue>(
            statusHandler, CreateInput(BotUserId),
            new RequestSetBotUpdatesStatus { PendingUpdatesCount = 7, Message = "webhook timeout" });

        var statusDoc = await mongo.Database.GetCollection<BotUpdatesStatusDocument>(SetBotUpdatesStatusHandler.CollectionName)
            .Find(x => x.BotId == BotUserId).FirstOrDefaultAsync();
        statusDoc.ShouldNotBeNull();
        statusDoc!.PendingUpdatesCount.ShouldBe(7);
        statusDoc.Message.ShouldBe("webhook timeout");
    }

    // --- 9. help.getCountriesList & help.getAppUpdate & help.dismissSuggestion ---

    [RequiresMongoDbFact]
    public async Task GetCountriesList_localizes_per_lang_GetAppUpdate_reads_mongo_and_DismissSuggestion_checks_hash()
    {
        using var mongo = EmbeddedMongoServer.Start();

        // Countries localization + distinct hashes per language
        var countryHelper = new Mock<ICountryHelper>();
        countryHelper.Setup(c => c.GetAllCountryList()).Returns(
        [
            new CountryItem(false, "DE", "Germany", null, [new CountryCodeItem("49", null, ["XXX XXXXXXX"], null)])
        ]);
        var countriesHandler = new GetCountriesListHandler(countryHelper.Object);

        var en = await InvokeAsync<RequestGetCountriesList, TCountriesList>(
            countriesHandler, CreateInput(), new RequestGetCountriesList { LangCode = "en", Hash = 0 });
        var ru = await InvokeAsync<RequestGetCountriesList, TCountriesList>(
            countriesHandler, CreateInput(), new RequestGetCountriesList { LangCode = "ru", Hash = 0 });

        en.Hash.ShouldNotBe(ru.Hash);
        ((TCountry)ru.Countries[0]).Name.ShouldBe("Германия");
        await InvokeAsync<RequestGetCountriesList, TCountriesListNotModified>(
            countriesHandler, CreateInput(), new RequestGetCountriesList { LangCode = "ru", Hash = ru.Hash });

        // AppUpdate from MongoDB matching Source & CanNotSkip/Popup
        await mongo.Database.GetCollection<AppUpdateDocument>(GetAppUpdateHandler.CollectionName)
            .InsertOneAsync(new AppUpdateDocument
            {
                Id = "android-11",
                Source = "android",
                VersionCode = 1100,
                Version = "11.0.0",
                Text = "Critical security update",
                Url = "https://updates.example/app.apk",
                CanNotSkip = false,
                Popup = true,
                Enabled = true
            });
        var appUpdateHandler = new GetAppUpdateHandler(mongo.Database);
        var appUpdate = await InvokeAsync<RequestGetAppUpdate, TAppUpdate>(
            appUpdateHandler, CreateInput(), new RequestGetAppUpdate { Source = "android" });
        appUpdate.Version.ShouldBe("11.0.0");
        appUpdate.CanNotSkip.ShouldBeTrue();

        await mongo.Database.GetCollection<AppUpdateDocument>(GetAppUpdateHandler.CollectionName)
            .InsertOneAsync(new AppUpdateDocument
            {
                Id = "desktop-12",
                Source = "desktop",
                VersionCode = 1201,
                Version = "12.0.1",
                Text = "Update via Telegram file delivery",
                Url = "https://updates.example/app.apk",
                DocumentId = 9001,
                DocumentAccessHash = 9002,
                DocumentDcId = 1,
                DocumentSize = 1024,
                DocumentMimeType = "application/vnd.android.package-archive",
                DocumentFileName = "testgram.apk",
                Enabled = true
            });
        var updateFileReference = new Mock<IFileReferenceHelper>();
        updateFileReference.Setup(f => f.Create(AccessHashType.Document, 9001)).Returns(new byte[20]);
        var documentUpdateHandler = new GetAppUpdateHandler(mongo.Database,
            fileReferenceHelper: updateFileReference.Object);
        var documentUpdate = await InvokeAsync<RequestGetAppUpdate, TAppUpdate>(
            documentUpdateHandler, CreateInput(), new RequestGetAppUpdate { Source = "desktop" });
        documentUpdate.Document.ShouldNotBeNull();
        documentUpdate.Url.ShouldBeNull();
        ((TDocument)documentUpdate.Document!).Size.ShouldBe(1024);

        // DismissSuggestion checks access hash
        var accessHash = new Mock<IAccessHashHelper2>();
        accessHash.Setup(a => a.CheckAccessHashAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IInputPeer>()))
            .Returns(Task.FromException(new RpcException(RpcErrors.RpcErrors400.ChannelInvalid)));
        var dismissHandler = new DismissSuggestionHandler(
            Mock.Of<IDismissedSuggestionAppService>(),
            Mock.Of<IPeerHelper>(),
            Mock.Of<IObjectMessageSender>(),
            accessHash.Object);

        var hashErr = await Should.ThrowAsync<RpcException>(() => dismissHandler.HandleAsync(
            CreateInput(UserId),
            new RequestDismissSuggestion
            {
                Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 999 },
                Suggestion = "CONVERT_GIGAGROUP"
            }));
        hashErr.RpcError.Message.ShouldBe("CHANNEL_INVALID");
    }

    // --- 10. users.getRequirementsToContact ---

    [Fact]
    public async Task GetRequirementsToContact_validates_access_hash_and_fromMessage_without_swallowing_RpcException()
    {
        var accessHash = new Mock<IAccessHashHelper2>();
        accessHash.Setup(a => a.CheckAccessHashAsync(
                It.IsAny<IRequestWithAccessHashKeyId>(), TargetUserId, 0, AccessHashType.User))
            .Returns(Task.FromException(new RpcException(RpcErrors.RpcErrors400.UserIdInvalid)));

        var fromMsgResolver = new Mock<IFromMessagePeerResolver>();
        fromMsgResolver.Setup(r => r.ResolveUserIdAsync(
                It.IsAny<IRequestInput>(), It.IsAny<IInputPeer>(), 55, TargetUserId))
            .ReturnsAsync(TargetUserId);

        var target = new Mock<IUserReadModel>(MockBehavior.Loose);
        target.SetupGet(u => u.UserId).Returns(TargetUserId);

        var userApp = new Mock<IUserAppService>();
        userApp.Setup(u => u.GetAsync(TargetUserId)).ReturnsAsync(target.Object);

        var paidPolicy = new Mock<IPaidMessagesPolicyService>();
        paidPolicy.Setup(p => p.GetRequiredStarsToSendAsync(UserId, TargetUserId)).ReturnsAsync(25L);

        var handler = new GetRequirementsToContactHandler(
            Mock.Of<IPeerHelper>(),
            userApp.Object,
            Mock.Of<IContactAppService>(),
            paidPolicy.Object,
            accessHash.Object,
            fromMsgResolver.Object);

        // Bad access hash MUST propagate RpcException (not be swallowed!)
        var err = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateInput(UserId),
            new RequestGetRequirementsToContact
            {
                Id = [new TInputUser { UserId = TargetUserId, AccessHash = 0 }]
            }));
        err.RpcError.Message.ShouldBe("USER_ID_INVALID");

        // TInputUserFromMessage resolves via IFromMessagePeerResolver
        var res = await InvokeAsync<RequestGetRequirementsToContact, TVector<IRequirementToContact>>(
            handler,
            CreateInput(UserId),
            new RequestGetRequirementsToContact
            {
                Id =
                [
                    new TInputUserFromMessage
                    {
                        Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 1 },
                        MsgId = 55,
                        UserId = TargetUserId
                    }
                ]
            });
        res.ShouldHaveSingleItem().ShouldBeOfType<TRequirementToContactPaidMessages>().StarsAmount.ShouldBe(25);
    }

    // --- 11. updates.getChannelDifference (ranges, RANGES_INVALID, Force, TooLong, access hash) ---

    [Fact]
    public async Task GetChannelDifference_validates_ranges_access_hash_and_returns_TooLong_unless_Force()
    {
        var channel = new Mock<IChannelReadModel>(MockBehavior.Loose);
        channel.SetupGet(c => c.ChannelId).Returns(ChannelId);
        channel.SetupGet(c => c.Pts).Returns(50_000);
        channel.SetupGet(c => c.TopMessageId).Returns(500);

        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(c => c.GetAsync(It.Is<long?>(id => id == ChannelId))).ReturnsAsync(channel.Object);
        channelApp.Setup(c => c.GetAsync(ChannelId)).ReturnsAsync(channel.Object);
        channelApp.Setup(c => c.SendRpcErrorIfNotChannelMemberAsync(It.IsAny<IRequestInput>(), channel.Object))
            .ReturnsAsync(false);

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetChannelMemberByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IChannelMemberReadModel>());
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetUpdatesQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<IUpdatesReadModel>)[]);

        var msgApp = new Mock<IMessageAppService>();
        msgApp.Setup(m => m.GetHistoryAsync(It.IsAny<GetHistoryInput>()))
            .ReturnsAsync(new GetMessageOutput { MessageList = [], ChannelList = [], UserList = [], Pts = 50_000 });
        msgApp.Setup(m => m.GetChannelDifferenceAsync(It.IsAny<GetDifferenceInput>()))
            .ReturnsAsync(new GetMessageOutput { MessageList = [], Pts = 50_000 });

        var accessHash = new Mock<IAccessHashHelper2>();
        accessHash.Setup(a => a.CheckAccessHashAsync(
                It.IsAny<IRequestWithAccessHashKeyId>(), ChannelId, 999, AccessHashType.Channel))
            .Returns(Task.FromException(new RpcException(RpcErrors.RpcErrors400.ChannelInvalid)));
        accessHash.Setup(a => a.CheckAccessHashAsync(
                It.IsAny<IRequestWithAccessHashKeyId>(), ChannelId, 123, AccessHashType.Channel))
            .Returns(Task.CompletedTask);

        var handler = new GetChannelDifferenceHandler(
            msgApp.Object,
            qp.Object,
            new RecordingAckCacheService(),
            Mock.Of<IDifferenceConverterService>(),
            NullLogger<GetChannelDifferenceHandler>.Instance,
            channelApp.Object,
            Mock.Of<IChannelPtsAllocator>(),
            Mock.Of<IChatInvitePeekService>(),
            Mock.Of<IBotGroupPrivacyFilter>(),
            accessHash.Object);

        // Invalid access hash -> CHANNEL_INVALID
        var hashErr = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateInput(UserId),
            new RequestGetChannelDifference
            {
                Channel = new TInputChannel { ChannelId = ChannelId, AccessHash = 999 },
                Filter = new TChannelMessagesFilterEmpty(),
                Pts = 1,
                Limit = 50
            }));
        hashErr.RpcError.Message.ShouldBe("CHANNEL_INVALID");

        // Invalid ranges (MaxId < MinId) -> 400 RANGES_INVALID
        var rangeErr = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateInput(UserId),
            new RequestGetChannelDifference
            {
                Channel = new TInputChannel { ChannelId = ChannelId, AccessHash = 123 },
                Filter = new TChannelMessagesFilter { Ranges = [new TMessageRange { MinId = 10, MaxId = 5 }] },
                Pts = 1,
                Limit = 50
            }));
        rangeErr.RpcError.Message.ShouldBe("RANGES_INVALID");

        // Huge pts gap with Force=false -> TChannelDifferenceTooLong
        var tooLong = await InvokeAsync<RequestGetChannelDifference, TChannelDifferenceTooLong>(
            handler,
            CreateInput(UserId),
            new RequestGetChannelDifference
            {
                Channel = new TInputChannel { ChannelId = ChannelId, AccessHash = 123 },
                Filter = new TChannelMessagesFilterEmpty(),
                Pts = 1,
                Limit = 50,
                Force = false
            });
        tooLong.Dialog.ShouldBeOfType<TDialog>().Pts.ShouldBe(50_000);

        // Same huge gap with Force=true -> skips TooLong and queries incremental difference
        await InvokeAsync<RequestGetChannelDifference, TChannelDifferenceEmpty>(
            handler,
            CreateInput(UserId),
            new RequestGetChannelDifference
            {
                Channel = new TInputChannel { ChannelId = ChannelId, AccessHash = 123 },
                Filter = new TChannelMessagesFilterEmpty(),
                Pts = 1,
                Limit = 50,
                Force = true
            });
    }

    // --- 12. updates.getDifference (AUTH_KEY_UNREGISTERED for userId==0 & PtsLimit) ---

    [Fact]
    public async Task GetDifference_throws_AUTH_KEY_UNREGISTERED_for_anonymous_and_honors_PtsLimit()
    {
        var observedLimit = -1;
        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetPtsByPeerIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IPtsReadModel?)null);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetPtsByPermAuthKeyIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IPtsForAuthKeyIdReadModel?)null);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetChannelIdListByMemberUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<long>)[]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetUpdatesByGlobalSeqNoQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<IUpdatesReadModel>)[]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetChannelUpdatesByGlobalSeqNoQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<IUpdatesReadModel>)[]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetUpdatesQuery>(), It.IsAny<CancellationToken>()))
            .Callback<IQuery<IReadOnlyCollection<IUpdatesReadModel>>, CancellationToken>((q, _) =>
            {
                observedLimit = ((GetUpdatesQuery)q).Limit;
            })
            .ReturnsAsync((IReadOnlyCollection<IUpdatesReadModel>)
            [
                new StubUpdatesReadModel { OwnerPeerId = UserId, Pts = 2, UpdatesType = UpdatesType.Updates },
                new StubUpdatesReadModel { OwnerPeerId = UserId, Pts = 3, UpdatesType = UpdatesType.Updates }
            ]);

        var converter = new RecordingDifferenceConverterService();
        var handler = new GetDifferenceHandler(
            new NoBotQtsCounter(),
            new StubMessageAppService(),
            new StubPtsHelper(),
            qp.Object,
            new RecordingAckCacheService(),
            converter,
            new InMemorySecretChatMessageStore());

        // userId == 0 -> 401 AUTH_KEY_UNREGISTERED
        var authErr = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateInput(userId: 0),
            new RequestGetDifference { Pts = 1, Date = 1_700_000_000, Qts = 0 }));
        authErr.RpcError.ErrorCode.ShouldBe(401);
        authErr.RpcError.Message.ShouldBe("AUTH_KEY_UNREGISTERED");

        // PtsLimit = 2 -> fetches one lookahead row. Exactly two rows are final.
        await handler.HandleAsync(
            CreateInput(UserId),
            new RequestGetDifference { Pts = 1, PtsLimit = 2, Date = 1_700_000_000, Qts = 0 });

        observedLimit.ShouldBe(3);
        converter.UpdatesTruncated.ShouldBeFalse();
    }
}
