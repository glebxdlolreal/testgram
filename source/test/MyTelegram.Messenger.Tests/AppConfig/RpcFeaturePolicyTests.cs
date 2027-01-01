using MongoDB.Driver;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Services.TLObjectConverters;
using P = MyTelegram.Schema.Payments;
using A = MyTelegram.Schema.Account;
using W = MyTelegram.Schema.Wallet;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MyTelegram.Messenger.Handlers;
using MyTelegram.Messenger.Handlers.LatestLayer.Feed;
using MyTelegram.Messenger.Services.AppConfig;
using MyTelegram.Messenger.Services.Auth;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Messages;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.AppConfig;

public class RpcFeaturePolicyTests
{
    private readonly IRequestInput _input = Mock.Of<IRequestInput>(i => i.UserId == 42);
    private readonly Mock<IUserAppService> _users = new(MockBehavior.Strict);

    [RequiresMongoDbFact]
    public async Task Registration_with_stale_transport_user_is_not_an_authenticated_session()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var guard = new AuthKeyBindingGuard(mongo.Database);
        var policy = new SessionAuthorizationPolicy(guard, new RpcFeaturePolicy(Mock.Of<IAppConfigHelper>(),
            _users.Object, Mock.Of<IPremiumPurchaseGate>(), Mock.Of<IStarsPurchaseGate>()));
        var input = Mock.Of<IRequestInput>(i => i.UserId == 42 && i.PermAuthKeyId == 11 && i.AuthKeyId == 12);
        var keys = mongo.Database.GetCollection<MongoDB.Bson.BsonDocument>("eventflow-authkeyreadmodel");
        await keys.InsertOneAsync(new() { ["AuthKeyId"] = 11L, ["IsActive"] = true, ["UserId"] = 0L });
        foreach (var signup in new IObject[] { new Schema.Auth.RequestSignUp(), new Schema.Auth.LayerN.RequestSignUp() })
        {
            var wrapped = new RequestInvokeWithoutUpdates { Query = signup };
            Assert.False(await policy.ValidateSessionAsync(input, wrapped));
            await policy.CheckAsync(input, signup);
        }
        await Assert.ThrowsAsync<RpcException>(() => policy.CheckAsync(input, new Schema.Auth.RequestLogOut()).AsTask());
    }

    [Fact]
    public async Task Admission_only_charges_verified_accounts_and_execution_rechecks_revocation()
    {
        var guard = new Mock<IAuthKeyBindingGuard>(MockBehavior.Strict);
        guard.Setup(g => g.EnsureLoginKeyAsync(11, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        guard.SetupSequence(g => g.EnsureActiveAsync(11, 42, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Returns(Task.FromException(new RpcException(RpcErrors.RpcErrors401.AuthKeyUnregistered)));
        var policy = new SessionAuthorizationPolicy(guard.Object, new RpcFeaturePolicy(Mock.Of<IAppConfigHelper>(),
            _users.Object, Mock.Of<IPremiumPurchaseGate>(), Mock.Of<IStarsPurchaseGate>()));
        var input = Mock.Of<IRequestInput>(i => i.UserId == 42 && i.PermAuthKeyId == 11);
        var query = new RequestSendMessage();
        (await policy.ValidateSessionAsync(input, new Schema.Auth.LayerN.RequestSendCode())).ShouldBeFalse();
        (await policy.ValidateSessionAsync(input, new Schema.Help.RequestGetConfig())).ShouldBeFalse();
        (await policy.ValidateSessionAsync(input, new RequestInvokeAfterMsg { Query = query })).ShouldBeTrue();
        var error = await Assert.ThrowsAsync<RpcException>(() => policy.CheckAsync(input, query).AsTask());
        error.RpcError.ErrorCode.ShouldBe(401);
    }

    [Fact]
    public async Task Revoked_session_cannot_mint_future_tokens_through_wrapped_logout()
    {
        var features = new RpcFeaturePolicy(Mock.Of<IAppConfigHelper>(), _users.Object,
            Mock.Of<IPremiumPurchaseGate>(), Mock.Of<IStarsPurchaseGate>());
        var guard = new Mock<IAuthKeyBindingGuard>(MockBehavior.Strict);
        var input = Mock.Of<IRequestInput>(i => i.UserId == 42 && i.PermAuthKeyId == 11 && i.AuthKeyId == 12);
        guard.Setup(g => g.EnsureActiveAsync(11, 42, It.IsAny<CancellationToken>()))
            .Returns(() => { RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError(); return Task.CompletedTask; });
        var policy = new SessionAuthorizationPolicy(guard.Object, features);
        var logout = new RequestInvokeWithoutUpdates { Query = new Schema.Auth.RequestLogOut() };
        await Assert.ThrowsAsync<RpcException>(() => policy.CheckAsync(input, logout).AsTask());
        guard.Setup(g => g.EnsureLoginKeyAsync(11, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        await policy.CheckAsync(input, new Schema.Auth.RequestSendCode());
        guard.Verify(g => g.EnsureActiveAsync(11, 42, It.IsAny<CancellationToken>()), Times.Once);
    }

    [RequiresMongoDbFact]
    public async Task Quarantined_key_can_bootstrap_but_must_be_replaced_before_login()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var guard = new AuthKeyBindingGuard(mongo.Database);
        var policy = new SessionAuthorizationPolicy(guard, new RpcFeaturePolicy(Mock.Of<IAppConfigHelper>(),
            _users.Object, Mock.Of<IPremiumPurchaseGate>(), Mock.Of<IStarsPurchaseGate>()));
        var input = Mock.Of<IRequestInput>(i => i.UserId == 42 && i.PermAuthKeyId == 11 && i.AuthKeyId == 12);
        var fresh = Mock.Of<IRequestInput>(i => i.PermAuthKeyId == 13);
        var keys = mongo.Database.GetCollection<MongoDB.Bson.BsonDocument>("eventflow-authkeyreadmodel");
        await keys.InsertOneAsync(new() { ["AuthKeyId"] = 11L, ["IsActive"] = true, ["UserId"] = 42L });
        var owners = mongo.Database.GetCollection<MongoDB.Bson.BsonDocument>("authkey-owner-registry");
        await owners.InsertOneAsync(new() { ["PermAuthKeyId"] = 11L, ["State"] = "Quarantined" });

        var config = new Schema.Help.RequestGetConfig();
        await policy.CheckAsync(input, new RequestInvokeWithoutUpdates { Query = config });
        await policy.CheckAsync(input, new Schema.Help.RequestGetNearestDc());
        Assert.False(await guard.CanPersonalizeConfigAsync(11, 42));
        await Assert.ThrowsAsync<RpcException>(() => policy.CheckAsync(input,
            new RequestInvokeWithTakeout { Query = config }).AsTask());
        await Assert.ThrowsAsync<RpcException>(() => guard.EnsureActiveAsync(11, 42));
        foreach (var request in new IObject[] { new Schema.Auth.RequestSendCode(), new Schema.Auth.RequestSignIn(),
                     new Schema.Auth.RequestSignUp(), new Schema.Auth.LayerN.RequestSignUp(),
                     new Schema.Auth.RequestInitPasskeyLogin() })
        {
            var error = await Assert.ThrowsAsync<RpcException>(() => policy.CheckAsync(input, request).AsTask());
            Assert.Equal(RpcErrors.RpcErrors406.AuthKeyDuplicated, error.RpcError);
            await policy.CheckAsync(fresh, request);
        }
        await Assert.ThrowsAsync<RpcException>(() => guard.EnsureActiveAsync(13, 42));

        var import = new Schema.Auth.RequestImportAuthorization();
        var wait = await Assert.ThrowsAsync<RpcException>(() => policy.CheckAsync(input,
            new RequestInvokeWithoutUpdates { Query = import }).AsTask());
        Assert.Equal(420, wait.RpcError.ErrorCode);
        Assert.Equal("FLOOD_WAIT_60", wait.RpcError.Message);
        await policy.CheckAsync(fresh, import);
    }

    [Fact]
    public async Task Dispatch_checks_inner_requests_and_reloads_permissions()
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection().Build();
        using var config = new AppConfigHelper(configuration: settings);
        var dispatched = 0;
        using var provider = new ServiceCollection()
            .AddSingleton<IRpcFeaturePolicy>(new RpcFeaturePolicy(config, _users.Object, Mock.Of<IPremiumPurchaseGate>(), Mock.Of<IStarsPurchaseGate>()))
            .AddSingleton<IObjectHandler>(new RecordingHandler<Schema.Feed.RequestGetFeed>(() => dispatched++)).BuildServiceProvider();
        var registry = new HandlerHelper(provider, NullLogger<HandlerHelper>.Instance);
        var query = new Schema.Feed.RequestGetFeed();
        Assert.True(registry.TryGetHandler(query.ConstructorId, out var handler));
        var wrapper = new InvokeWithoutUpdatesHandler(registry);
        var wrapped = new RequestInvokeWithoutUpdates { Query = query };
        Assert.Equal("FEATURE_DISABLED", (await Assert.ThrowsAsync<RpcException>(() => handler.HandleAsync(_input, query))).Message);
        await Assert.ThrowsAsync<RpcException>(() => wrapper.HandleAsync(_input, wrapped));
        settings["App:AppConfig:news_feed"] = "enabled";
        settings.Reload();
        await wrapper.HandleAsync(_input, wrapped);
        settings["App:AppConfig:news_feed"] = "premium";
        settings.Reload();
        _users.Setup(u => u.CheckAccountPremiumStatusAsync(42)).Returns(Task.CompletedTask);
        await handler.HandleAsync(_input, query);
        Assert.Equal(2, dispatched);
        _users.Verify(u => u.CheckAccountPremiumStatusAsync(42), Times.Once);
    }

    [Fact]
    public async Task Missing_permissions_fail_closed_but_allow_turning_translation_off()
    {
        var policy = new RpcFeaturePolicy(Mock.Of<IAppConfigHelper>(), _users.Object, Mock.Of<IPremiumPurchaseGate>(), Mock.Of<IStarsPurchaseGate>());
        IObject[] blocked = [new Schema.Channels.RequestEditChannelNews(), new RequestReportFeedEvents(),
            new Schema.Communities.RequestCreate(), new Schema.Wallet.RequestGetState(), new Schema.Payments.RequestWithdrawStarsRevenueToWallet(),
            new RequestGetWidgetPublicData(), new Schema.Bots.RequestEditProfileWidgetData(), new RequestInviteUsersToBot(),
            new RequestTranslateRichMessage(), new RequestComposeMessageWithAI { TranslateToLang = "en" },
            new RequestComposeRichMessageWithAI { TranslateToLang = "en" }, new RequestTogglePeerTranslations(),
            new Schema.Channels.RequestToggleAutotranslation { Enabled = true }];
        foreach (var request in blocked)
            await Assert.ThrowsAsync<RpcException>(() => policy.CheckAsync(_input, request).AsTask());
        await policy.CheckAsync(_input, new RequestTogglePeerTranslations { Disabled = true });
        await policy.CheckAsync(_input, new Schema.Channels.RequestToggleAutotranslation { Enabled = false });
        await policy.CheckAsync(_input, new RequestComposeMessageWithAI { Proofread = true });
        await policy.CheckAsync(_input, new RequestSendMessage());
    }
    private sealed class RecordingHandler<T>(Action execute) : BaseObjectHandler<T, IObject> where T : IRequest<IObject>
    {
        protected override Task<IObject> HandleCoreAsync(IRequestInput request, T obj)
        {
            execute();
            return Task.FromResult<IObject>(obj);
        }
    }

    private sealed class Forward(IHandlerHelper helper, IRequestConverter<RequestInvokeWithoutUpdates, Schema.Feed.RequestGetFeed> converter)
        : ForwardRequestToNewHandler<RequestInvokeWithoutUpdates, Schema.Feed.RequestGetFeed>(helper, converter);

    [Fact]
    public async Task Deferred_and_converted_calls_use_current_policy_before_execution()
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection().Build();
        settings["App:AppConfig:news_feed"] = "enabled";
        using var config = new AppConfigHelper(configuration: settings);
        var calls = 0;
        using var provider = new ServiceCollection()
            .AddSingleton<IRpcFeaturePolicy>(new RpcFeaturePolicy(config, _users.Object, Mock.Of<IPremiumPurchaseGate>(), Mock.Of<IStarsPurchaseGate>()))
            .AddSingleton<IObjectHandler>(new RecordingHandler<Schema.Feed.RequestGetFeed>(() => calls++))
            .BuildServiceProvider();
        var registry = new HandlerHelper(provider, NullLogger<HandlerHelper>.Instance);
        var sender = new Mock<IObjectMessageSender>();
        var processor = new InvokeAfterMsgProcessor(registry, sender.Object, NullLogger<InvokeAfterMsgProcessor>.Instance);
        var query = new Schema.Feed.RequestGetFeed();
        processor.Enqueue(123, _input, query);
        settings["App:AppConfig:news_feed"] = "disabled";
        settings.Reload();
        await processor.HandleAsync(123);
        sender.Verify(s => s.SendMessageToPeerAsync(It.IsAny<RequestInfo>(), It.Is<TRpcResult>(r =>
            ((TRpcError)r.Result).ErrorMessage == "FEATURE_DISABLED")), Times.Once);
        await Assert.ThrowsAsync<RpcException>(() => processor.HandleAsync(_input, query));
        var converter = new Mock<IRequestConverter<RequestInvokeWithoutUpdates, Schema.Feed.RequestGetFeed>>();
        converter.Setup(c => c.ToLatestLayerData(_input, It.IsAny<RequestInvokeWithoutUpdates>())).Returns(query);
        var forward = new Forward(registry, converter.Object);
        await Assert.ThrowsAsync<RpcException>(() => forward.HandleAsync(_input, new RequestInvokeWithoutUpdates()));
        Assert.Equal(0, calls);
    }

    public static IEnumerable<object[]> Cases()
    {
        static object[] Flag(string key, IObject query, bool inverse = false) => [key, query, inverse ? "false" : "true", inverse ? "true" : "false"];
        static object[] Limit(string key, IObject query) => [key, query, "1", "0"];
        static object[] Mode(string key, IObject query) => [key, query, "enabled", "disabled"];
        yield return Mode("news_feed", new Schema.Feed.RequestGetFeed());
        yield return Mode("stories_posting", new Schema.Stories.RequestCanSendStory());
        yield return Mode("stories_entities", new Schema.Stories.RequestEditStory { Entities = [new TMessageEntityBold()] });
        yield return Mode("rich_message_posting", new RequestSendMessage { RichMessage = new TInputRichMessage() });
        yield return Mode("translations_manual_enabled", new RequestTranslateRichMessage());
        yield return Mode("translations_auto_enabled", new Schema.Channels.RequestToggleAutotranslation { Enabled = true });
        yield return Flag("upload_markup_video", new Schema.Photos.RequestUploadProfilePhoto { VideoEmojiMarkup = new TVideoSizeEmojiMarkup() });
        yield return ["stargifts_stars_resale", new P.RequestGetPaymentForm { Invoice = new TInputInvoiceStarGiftResale() }, "default", "hidden"];
        yield return ["stargifts_ton_resale", new P.RequestSendStarsForm { Invoice = new TInputInvoiceStarGiftResale { Ton = true } }, "default", "hidden"];
        yield return Flag("wallet_available", new W.RequestGetState());
        yield return Flag("wallet_staking", new W.RequestStake());
        yield return Limit("wallet_gasless_daily_transfers", new W.RequestGetGaslessInfo());
        yield return Limit("community_peers_limit", new Schema.Communities.RequestCreate());
        yield return Limit("community_bot_peers_limit", new Schema.Communities.RequestTogglePeerLink { Peer = new TInputPeerUser() });
        yield return Limit("bot_additional_usernames_limit", new Schema.Bots.RequestAddUsername());
        yield return Limit("ephemeral_welcome_messages_max", new Schema.Ephemeral.RequestGetWelcomeMessages());
        yield return Limit("passkeys_account_passkeys_max", new A.RequestInitPasskeyRegistration());
        yield return Flag("bot_invites_enabled", new RequestInviteUsersToBot());
        yield return Flag("starref_program_allowed", new Schema.Bots.RequestUpdateStarRefProgram());
        yield return Flag("starref_connect_allowed", new P.RequestConnectStarRefBot());
        yield return Flag("widgets_disabled", new RequestSendMedia { Media = new TInputMediaInvoice { ExtendedMedia = new TInputMediaWidgetId() } }, true);
        yield return Flag("web_widgets_disabled", new Schema.Bots.RequestGetProfileWidgetPublicData(), true);
        yield return Flag("summarize_enabled", new RequestSummarizeText());
        yield return Flag("autoarchive_setting_available", new A.RequestSetGlobalPrivacySettings { Settings = new TGlobalPrivacySettings { ArchiveAndMuteNewNoncontactPeers = true } });
        yield return Flag("stars_paid_reactions_available", new RequestGetPaidReactionPrivacy());
        yield return Limit("stars_paid_reaction_amount_max", new RequestSendPaidReaction { Count = 1 });
        yield return Flag("stars_paid_messages_available", new Schema.Channels.RequestUpdatePaidMessagesPrice { SendPaidMessagesStars = 1 });
        yield return Limit("stars_paid_message_amount_max", new A.RequestSetGlobalPrivacySettings { Settings = new TGlobalPrivacySettings { NoncontactPeersPaidStars = 1 } });
        yield return Limit("stars_paid_post_amount_max", new RequestSendMedia { Media = new TInputMediaPaidMedia { StarsAmount = 1 } });
        yield return Limit("stories_area_url_max", new Schema.Stories.RequestSendStory { MediaAreas = [new TMediaAreaUrl()] });
        yield return Limit("stories_suggested_reactions_limit_default", new Schema.Stories.RequestSendStory { MediaAreas = [new TMediaAreaSuggestedReaction()] });
        yield return Limit("stories_suggested_reactions_limit_premium", new Schema.Stories.RequestEditStory { MediaAreas = [new TMediaAreaSuggestedReaction()] });
        yield return ["ton_stakedice_stake_amount_max", new RequestSendMedia { Media = new TInputMediaStakeDice { TonAmount = 50000000000 } }, "50000000000", "49999999999"];
        yield return ["ton_stakedice_stake_amount_min", new RequestSendMedia { Media = new TInputMediaStakeDice { TonAmount = 100000000 } }, "100000000", "100000001"];
        yield return Limit("poll_countries_max", new RequestSendMedia { Media = new TInputMediaPoll { Poll = new TPoll { CountriesIso2 = ["GB"] } } });
        yield return Flag("stars_gifts_enabled", new P.RequestGetStarsGiftOptions());
        yield return Flag("giveaway_gifts_purchase_available", new P.RequestGetStarsGiveawayOptions());
        yield return Flag("stars_spend_topup_invoice_disabled", new P.RequestSendStarsForm { Invoice = new TInputInvoiceStars
            { Purpose = new TInputStorePaymentStarsTopup { SpendPurposePeer = new TInputPeerSelf() } } }, true);
        yield return Flag("stargifts_blocked", new P.RequestGetPaymentForm { Invoice = new TInputInvoiceStarGift() }, true);
        yield return Flag("channel_revenue_withdrawal_enabled", new P.RequestGetStarsRevenueWithdrawalUrl());
        yield return Flag("stargifts_fragment_resale_enabled", new P.RequestGetResaleStarGifts { FragmentOnly = true });
        yield return Flag("stars_resale_ton_topup_enabled", new P.RequestBuyStarGiftOnchain());
        yield return Flag("stargifts_fixed_sale_enabled", new P.RequestUpdateStarGiftOnchainPrice());
        yield return Flag("onchain_stargift_offers_enabled", new P.RequestSendStarGiftOnchainOffer());
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Effective_permissions_control_direct_and_wrapped_execution(string key, IObject query, string allow, string deny)
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection().Build();
        settings["App:AppConfig:wallet_available"] = "true";
        settings["App:AppConfig:widgets_disabled"] = "true";
        settings["App:AppConfig:web_widgets_disabled"] = "true";
        var premiumCaller = key.EndsWith("_premium", StringComparison.Ordinal);
        _users.Setup(u => u.GetAsync((long?)42)).ReturnsAsync(Mock.Of<MyTelegram.ReadModel.Interfaces.IUserReadModel>(u => u.Premium == premiumCaller));
        var path = "App:AppConfig:" + key;
        settings[path] = allow;
        using var config = new AppConfigHelper(configuration: settings);
        var calls = 0;
        var handler = (IObjectHandler)Activator.CreateInstance(typeof(RecordingHandler<>).MakeGenericType(query.GetType()), (Action)(() => calls++))!;
        using var provider = new ServiceCollection()
            .AddSingleton<IRpcFeaturePolicy>(new RpcFeaturePolicy(config, _users.Object, Mock.Of<IPremiumPurchaseGate>(), Mock.Of<IStarsPurchaseGate>()))
            .AddSingleton(handler).BuildServiceProvider();
        var registry = new HandlerHelper(provider, NullLogger<HandlerHelper>.Instance);
        Assert.True(registry.TryGetHandler(query.ConstructorId, out var direct));
        var wrapper = new InvokeWithoutUpdatesHandler(registry);
        var wrapped = new RequestInvokeWithoutUpdates { Query = query };
        var hash = config.GetAppConfigHash();
        await direct.HandleAsync(_input, query);
        await wrapper.HandleAsync(_input, wrapped);
        Assert.Equal(2, calls);
        foreach (var value in new[] { deny, "unexpected", "__REMOVE__" })
        {
            settings[path] = value;
            settings.Reload();
            Assert.NotEqual(hash, config.GetAppConfigHash());
            var error = await Assert.ThrowsAsync<RpcException>(() => direct.HandleAsync(_input, query));
            Assert.Equal(error.Message, (await Assert.ThrowsAsync<RpcException>(() => wrapper.HandleAsync(_input, wrapped))).Message);
            Assert.Equal(2, calls);
        }
        settings[path] = "";
        settings.Reload();
        Assert.False(config.HasExplicitOverride(key));
        if (allow != "enabled") return;
        settings[path] = "premium";
        settings.Reload();
        _users.Setup(u => u.CheckAccountPremiumStatusAsync(42)).Returns(Task.FromException(new RpcException(new RpcError(400, "PREMIUM_ACCOUNT_REQUIRED"))));
        Assert.Equal("PREMIUM_ACCOUNT_REQUIRED", (await Assert.ThrowsAsync<RpcException>(() => wrapper.HandleAsync(_input, wrapped))).Message);
        Assert.Equal(2, calls);
        _users.Setup(u => u.CheckAccountPremiumStatusAsync(42)).Returns(Task.CompletedTask);
        await direct.HandleAsync(_input, query);
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData("stars_purchase_blocked", "PAYMENT_UNSUPPORTED")]
    [InlineData("premium_purchase_blocked", "PREMIUM_CURRENTLY_UNAVAILABLE")]
    public async Task Purchase_blocks_apply_to_the_caller_and_survive_missing_or_invalid_overrides(string key, string error)
    {
        using var mongo = EmbeddedMongoServer.Start();
        var settings = new ConfigurationBuilder().AddInMemoryCollection().Build();
        using var config = new AppConfigHelper(configuration: settings);
        var premium = key == "premium_purchase_blocked";
        var collection = premium ? PremiumPurchaseGate.CollectionName : StarsPurchaseGate.CollectionName;
        await mongo.Database.GetCollection<MongoDB.Bson.BsonDocument>(collection)
            .InsertOneAsync(new MongoDB.Bson.BsonDocument("_id", 42L));
        var policy = new RpcFeaturePolicy(config, _users.Object, new PremiumPurchaseGate(mongo.Database, config),
            new StarsPurchaseGate(mongo.Database, config));
        IObject query = premium ? new P.RequestGetPremiumGiftCodeOptions() : new P.RequestGetStarsTopupOptions();
        var allowed = Mock.Of<IRequestInput>(i => i.UserId == 43);
        await policy.CheckAsync(allowed, query);
        Assert.Equal(error, (await Assert.ThrowsAsync<RpcException>(() => policy.CheckAsync(_input, query).AsTask())).Message);
        foreach (var value in new[] { "true", "unexpected", "__REMOVE__" })
        {
            settings["App:AppConfig:" + key] = value;
            settings.Reload();
            Assert.Equal(error, (await Assert.ThrowsAsync<RpcException>(() => policy.CheckAsync(allowed, query).AsTask())).Message);
        }
        await policy.CheckAsync(_input, new P.RequestSendStarsForm { Invoice = new TInputInvoiceMessage() });
    }

    [Fact]
    public async Task Privacy_exception_and_price_exemptions_do_not_restrict_free_messages()
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection().Build();
        settings["App:AppConfig:stars_paid_messages_available"] = "false";
        using var config = new AppConfigHelper(configuration: settings);
        var policy = new RpcFeaturePolicy(config, _users.Object, Mock.Of<IPremiumPurchaseGate>(), Mock.Of<IStarsPurchaseGate>());
        var query = new A.RequestSetGlobalPrivacySettings { Settings = new TGlobalPrivacySettings { NewNoncontactPeersRequirePremium = true } };
        _users.Setup(u => u.CheckAccountPremiumStatusAsync(42)).Returns(Task.FromException(new RpcException(new RpcError(400, "PREMIUM_ACCOUNT_REQUIRED"))));
        var denied = await Assert.ThrowsAsync<RpcException>(() => policy.CheckAsync(_input, query).AsTask());
        Assert.Equal(403, denied.RpcError.ErrorCode);
        settings["App:AppConfig:new_noncontact_peers_require_premium_without_ownpremium"] = "true";
        settings.Reload();
        await policy.CheckAsync(_input, query);
        await policy.CheckAsync(_input, new RequestSendMessage { AllowPaidStars = 100 });
        await policy.CheckAsync(_input, new Schema.Channels.RequestUpdatePaidMessagesPrice { SendPaidMessagesStars = 0 });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public void Call_limits_and_story_viewer_window_honor_zero_and_boundaries(int limit)
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection().Build();
        settings["App:AppConfig:conference_call_size_limit"] = (limit + 1).ToString();
        settings["App:AppConfig:groupcall_video_participants_max"] = limit.ToString();
        settings["App:AppConfig:story_viewers_expire_period"] = limit.ToString();
        using var config = new AppConfigHelper(configuration: settings);
        var call = new MyTelegram.Messenger.Services.Phone.GroupCallDocument();
        Assert.Equal(limit, Handlers.LatestLayer.Phone.JoinGroupCallHandler.GetParticipantLimit(call, config));
        call.Conference = true;
        Assert.Equal(limit + 1, Handlers.LatestLayer.Phone.JoinGroupCallHandler.GetParticipantLimit(call, config));
        call.Conference = false;
        call.RtmpStream = true;
        Assert.Equal(int.MaxValue, Handlers.LatestLayer.Phone.JoinGroupCallHandler.GetParticipantLimit(call, config));
        var story = new StoryDocument { OwnerPeerType = StoryHelper.PeerTypeUser, ExpireDate = 100 };
        var provider = new StoryConfigProvider(config);
        Assert.False(StoryViewerWindow.Expired(story, 99 + limit, provider));
        Assert.True(StoryViewerWindow.Expired(story, 100 + limit, provider));
    }

    [Fact]
    public async Task User_quota_combines_active_and_rolling_windows()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var stories = mongo.Database.GetCollection<StoryDocument>("stories");
        var settings = new ConfigurationBuilder().AddInMemoryCollection().Build();
        settings["App:AppConfig:story_expiring_limit_default"] = "3";
        using var config = new AppConfigHelper(configuration: settings);
        var provider = new StoryConfigProvider(config);
        const long now = 2000000000;
        await stories.InsertManyAsync(Enumerable.Range(0, 11).Select(i => new StoryDocument
        {
            OwnerPeerId = i == 10 ? 2 : 1, OwnerPeerType = StoryHelper.PeerTypeUser, StoryId = i,
            Date = now - (i < 2 ? 1 : 8 * 86400), ExpireDate = now + 1, Deleted = i > 0
        }));
        Assert.Equal(0, await StoryPostingQuota.RemainingAsync(stories, provider, 1, false, now));
        settings["App:AppConfig:stories_sent_monthly_limit_default"] = "20";
        settings.Reload();
        Assert.Equal(1, await StoryPostingQuota.RemainingAsync(stories, provider, 1, false, now));
        Assert.Equal(99, await StoryPostingQuota.RemainingAsync(stories, provider, 1, true, now));
        Assert.Equal(3, await StoryPostingQuota.RemainingAsync(stories, provider, 2, false, now));
        Assert.Equal(3, await StoryPostingQuota.RemainingAsync(stories, provider, 1, false, now + 30 * 86400));
    }
}
