using System.Buffers;
using System.IO.Hashing;
using System.Reflection;
using EventFlow;
using EventFlow.Queries;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using Moq;
using MyTelegram.Core;
using MyTelegram.Messenger.Handlers.LatestLayer.Account;
using MyTelegram.Messenger.Handlers.LatestLayer.Help;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Messenger.Services.AppConfig;
using MyTelegram.Messenger.Services.Emoji;
using MyTelegram.Messenger.Services.Entities;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.Profile;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.StarsSubscriptions;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Messenger.Services.Transcription;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Account;
using MyTelegram.Schema.Help;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.AppConfig;

/// <summary>
/// help.getAppConfig answers appConfigNotModified when the client quotes the current hash, so the hash
/// must follow the config's content: a stale constant keeps clients on an old config forever.
/// </summary>
public class AppConfigHashTests
{
    [Fact]
    public void The_hash_is_derived_from_the_served_config()
    {
        var helper = new AppConfigHelper();
        var writer = new ArrayBufferWriter<byte>();
        ((TJsonObject)helper.GetAppConfig()).Serialize(writer);

        helper.GetAppConfigHash().ShouldBe((int)XxHash32.HashToUInt32(writer.WrittenSpan));
        helper.GetAppConfigHash().ShouldNotBe(0);
    }

    [Fact]
    public void Every_instance_reports_the_same_hash()
    {
        new AppConfigHelper().GetAppConfigHash().ShouldBe(new AppConfigHelper().GetAppConfigHash());
    }

    [Fact]
    public void Shared_app_config_has_no_duplicate_keys_and_exposes_all_new_client_keys()
    {
        var config = (TJsonObject)new AppConfigHelper().GetAppConfig();
        var entries = config.Value.OfType<TJsonObjectValue>().ToList();

        var duplicates = entries
            .GroupBy(e => e.Key, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        duplicates.ShouldBeEmpty();

        var map = entries.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);

        // AI compose tones (saved tones are enabled; no generated examples)
        ((TJsonNumber)map["aicompose_tone_examples_num"]).Value.ShouldBe(3);
        ((TJsonNumber)map["aicompose_tone_prompt_length_max"]).Value.ShouldBe(1024);
        ((TJsonNumber)map["aicompose_tone_saved_limit_default"]).Value.ShouldBe(5);
        ((TJsonNumber)map["aicompose_tone_saved_limit_premium"]).Value.ShouldBe(20);
        ((TJsonNumber)map["aicompose_tone_title_length_max"]).Value.ShouldBe(12);

        // Polls
        ((TJsonNumber)map["poll_answer_delete_period"]).Value.ShouldBe(300);
        ((TJsonNumber)map["poll_answer_length_max"]).Value.ShouldBe(100);
        ((TJsonNumber)map["poll_answers_max"]).Value.ShouldBe(12);
        ((TJsonNumber)map["poll_caption_length_max"]).Value.ShouldBe(300);
        ((TJsonNumber)map["poll_close_period_max"]).Value.ShouldBe(2628000);
        ((TJsonNumber)map["poll_countries_max"]).Value.ShouldBe(12);
        ((TJsonNumber)map["poll_question_length_max"]).Value.ShouldBe(255);
        ((TJsonNumber)map["poll_solution_length_max"]).Value.ShouldBe(200);

        // Messages, rich messages, drafts, communities, welcome messages
        ((TJsonNumber)map["message_length_limit_default"]).Value.ShouldBe(4096);
        ((TJsonNumber)map["message_length_limit_premium"]).Value.ShouldBe(8192);
        ((TJsonBool)map["message_primary_edited_date"]).Value.ShouldBeFalse();
        ((TJsonNumber)map["message_typing_draft_ttl"]).Value.ShouldBe(30);
        ((TJsonNumber)map["rich_message_length_limit"]).Value.ShouldBe(32768);
        ((TJsonNumber)map["rich_message_max_blocks"]).Value.ShouldBe(500);
        ((TJsonNumber)map["rich_message_max_depth"]).Value.ShouldBe(16);
        ((TJsonNumber)map["rich_message_max_media"]).Value.ShouldBe(50);
        ((TJsonNumber)map["rich_message_max_table_cols"]).Value.ShouldBe(20);
        ((TJsonString)map["rich_message_posting"]).Value.ShouldBe("enabled");
        ((TJsonNumber)map["community_peers_limit"]).Value.ShouldBe(100);
        ((TJsonNumber)map["community_bot_peers_limit"]).Value.ShouldBe(100);
        ((TJsonNumber)map["ephemeral_welcome_messages_max"]).Value.ShouldBe(3);

        // Group calls & live streams
        ((TJsonNumber)map["group_call_message_length_limit"]).Value.ShouldBe(128);
        ((TJsonNumber)map["group_call_message_ttl"]).Value.ShouldBe(10);
        ((TJsonNumber)map["group_call_dred_loss"]).Value.ShouldBe(25);
        ((TJsonNumber)map["stars_groupcall_message_amount_max"]).Value.ShouldBe(35000);
        ((TJsonNumber)map["stars_live_stream_pin_amount_max"]).Value.ShouldBe(35000);
        var groupCallTiers = ((TJsonArray)map["stars_groupcall_message_limits"]).Value.OfType<TJsonObject>().ToList();
        groupCallTiers.Count.ShouldBe(8);
        groupCallTiers.ShouldContain(t => t.Value.OfType<TJsonObjectValue>().Any(kv => kv.Key == "stars" && ((TJsonNumber)kv.Value).Value == 0));

        // Star gifts crafting & resale
        var craftRows = ((TJsonArray)map["stargifts_craft_attribute_permilles"]).Value.OfType<TJsonArray>().ToList();
        craftRows.Count.ShouldBe(4);
        for (var i = 0; i < 4; i++)
        {
            var row = craftRows[i].Value.OfType<TJsonNumber>().Select(n => (int)n.Value).ToList();
            row.Count.ShouldBe(i + 1);
            row.ShouldAllBe(v => v > 0 && v <= 1000);
        }

        ((TJsonBool)map["stargifts_craft_minted_first_source"]).Value.ShouldBeFalse();
        ((TJsonBool)map["stargifts_fixed_sale_enabled"]).Value.ShouldBeFalse();
        ((TJsonBool)map["stargifts_fragment_resale_enabled"]).Value.ShouldBeFalse();
        ((TJsonBool)map["onchain_stargift_offers_enabled"]).Value.ShouldBeFalse();
        ((TJsonBool)map["stars_resale_ton_topup_enabled"]).Value.ShouldBeFalse();
        ((TJsonBool)map["stars_spend_topup_invoice_disabled"]).Value.ShouldBeTrue();
        ((TJsonNumber)map["stargifts_merged_resale_collections_limit"]).Value.ShouldBe(5);
        ((TJsonString)map["stargifts_stars_resale"]).Value.ShouldBe("default");
        ((TJsonString)map["stargifts_ton_resale"]).Value.ShouldBe("default");

        // Bots, passkeys, stories, channels, wallet, misc
        ((TJsonNumber)map["bot_additional_usernames_limit"]).Value.ShouldBe(0);
        ((TJsonArray)map["bot_allowed_suffixes"]).Value.OfType<TJsonString>().Select(s => s.Value).ShouldContain("bot");
        ((TJsonBool)map["ios_display_passkeys"]).Value.ShouldBeTrue();
        ((TJsonNumber)map["ios_disable_parallel_channel_reset"]).Value.ShouldBe(1);
        ((TJsonNumber)map["channel_color_level_min"]).Value.ShouldBe(5);
        ((TJsonNumber)map["channel_profile_color_level_min"]).Value.ShouldBe(5);
        map.ShouldNotContainKey("music_search_username");
        map.ShouldNotContainKey("weather_search_username");
        map.ShouldNotContainKey("stories_venue_search_username");
        map.ShouldNotContainKey("old_wallet_bot_username");
        ((TJsonString)map["news_feed"]).Value.ShouldBe("disabled");
        ((TJsonString)map["speech_to_text"]).Value.ShouldBe("enabled");
        ((TJsonBool)map["summarize_enabled"]).Value.ShouldBeFalse();
        ((TJsonBool)map["wallet_available"]).Value.ShouldBeFalse();
        ((TJsonBool)map["wallet_staking"]).Value.ShouldBeFalse();
        ((TJsonNumber)map["wallet_transfer_min_nanos"]).Value.ShouldBe(100000000);
        ((TJsonNumber)map["wallet_gasless_min_nanos"]).Value.ShouldBe(100000000);
        ((TJsonNumber)map["wallet_gasless_daily_transfers"]).Value.ShouldBe(0);
        ((TJsonNumber)map["ton_stakedice_stake_amount_min"]).Value.ShouldBe(100000000);
        ((TJsonNumber)map["ton_stakedice_stake_amount_max"]).Value.ShouldBe(50000000000);
        ((TJsonArray)map["ton_stakedice_stake_suggested_amounts"]).Value.Count.ShouldBe(6);
        ((TJsonBool)map["stories_all_hidden"]).Value.ShouldBeFalse();
        ((TJsonBool)map["stories_export_nopublic_link"]).Value.ShouldBeFalse();
        ((TJsonNumber)map["story_expire_period"]).Value.ShouldBe(86400);
        ((TJsonString)map["youtube_pip"]).Value.ShouldBe("inapp");
        ((TJsonString)map["freeze_appeal_url"]).Value.ShouldBe("https://t.me/spambot");
        ((TJsonNumber)map["test"]).Value.ShouldBe(1);
        ((TJsonArray)map["premium_promo_order"]).Value.OfType<TJsonString>().Select(s => s.Value)
            .ShouldContain("rich_formatting");
        ((TJsonArray)map["whitelisted_domains"]).Value.OfType<TJsonString>().Select(s => s.Value)
            .ShouldContain("instantview.telegram.org");

        // Dynamic per-account/per-session keys must not be baked into the shared static config
        map.ShouldNotContainKey("phone_country_iso2");
        map.ShouldNotContainKey("call_requests_disabled");
    }

    [Fact]
    public async Task Wallet_visibility_is_account_specific_and_invalidates_the_cached_hash()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["App:AppConfig:wallet_available"] = "true"
        }).Build();
        using var helper = new AppConfigHelper(configuration: configuration);
        var registry = new Mock<MyTelegram.Messenger.Services.Wallets.IWalletAvailability>();
        registry.Setup(x => x.HasWalletAsync(1)).ReturnsAsync(true);
        var handler = new GetAppConfigHandler(helper, Mock.Of<IEmojiSoundAppConfigBuilder>(),
            Mock.Of<ITranscriptionAppConfigBuilder>(), Mock.Of<IPremiumPurchaseGate>(), Mock.Of<IStarsPurchaseGate>(),
            Mock.Of<IStarsSubscriptionSuggestionService>(), Mock.Of<IUserAppService>(),
            Mock.Of<IDismissedSuggestionAppService>(), Mock.Of<IFactCheckService>(), wallets: registry.Object);
        static bool Visible(TAppConfig response) => ((TJsonObject)response.Config).Value.OfType<TJsonObjectValue>()
            .Single(x => x.Key == "wallet_available").Value.ShouldBeOfType<TJsonBool>().Value;
        var before = (await InvokeHandlerAsync(handler, 2, 22, 0)).ShouldBeOfType<TAppConfig>();
        Visible(before).ShouldBeFalse();
        var other = (await InvokeHandlerAsync(handler, 1, 11, before.Hash)).ShouldBeOfType<TAppConfig>();
        Visible(other).ShouldBeTrue();
        registry.Setup(x => x.HasWalletAsync(2)).ReturnsAsync(true);
        var after = (await InvokeHandlerAsync(handler, 2, 22, before.Hash)).ShouldBeOfType<TAppConfig>();
        Visible(after).ShouldBeTrue();
        (await InvokeHandlerAsync(handler, 2, 22, after.Hash)).ShouldBeOfType<TAppConfigNotModified>();
    }

    [Fact]
    public async Task GetAppConfigHandler_emits_phone_country_iso2_call_requests_disabled_and_summarize_enabled_with_hash_invalidation()
    {
        const long userId = 10042L;
        const long permAuthKeyId = 99887766L;

        var appConfigHelper = new AppConfigHelper();
        var user = new Mock<IUserReadModel>();
        user.SetupGet(u => u.UserId).Returns(userId);
        user.SetupGet(u => u.Bot).Returns(false);
        user.SetupGet(u => u.Birthday).Returns(new Birthday(1, 1, 1995));
        user.SetupGet(u => u.PhoneNumber).Returns("4915123456789"); // DE

        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(u => u.GetAsync((long?)userId)).ReturnsAsync(user.Object);

        var device = new Mock<IDeviceReadModel>();
        device.SetupGet(d => d.CallRequestsDisabled).Returns(true);
        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor
            .Setup(q => q.ProcessAsync(It.Is<GetDeviceByAuthKeyIdQuery>(x => x.AuthKeyId == permAuthKeyId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(device.Object);

        var aiTextService = new Mock<IAiTextService>();
        aiTextService.SetupGet(a => a.IsEnabled).Returns(true);

        var handler = new GetAppConfigHandler(
            appConfigHelper,
            Mock.Of<IEmojiSoundAppConfigBuilder>(),
            Mock.Of<ITranscriptionAppConfigBuilder>(),
            Mock.Of<IPremiumPurchaseGate>(),
            Mock.Of<IStarsPurchaseGate>(),
            Mock.Of<IStarsSubscriptionSuggestionService>(),
            userAppService.Object,
            Mock.Of<IDismissedSuggestionAppService>(),
            Mock.Of<IFactCheckService>(),
            queryProcessor.Object,
            aiTextService.Object);

        var result = (await InvokeHandlerAsync(handler, userId, permAuthKeyId, 0)).ShouldBeOfType<TAppConfig>();
        var map = ((TJsonObject)result.Config).Value.OfType<TJsonObjectValue>().ToDictionary(v => v.Key, v => v.Value);

        map["phone_country_iso2"].ShouldBeOfType<TJsonString>().Value.ShouldBe("DE");
        map["call_requests_disabled"].ShouldBeOfType<TJsonBool>().Value.ShouldBeTrue();
        map["summarize_enabled"].ShouldBeOfType<TJsonBool>().Value.ShouldBeTrue();
        result.Hash.ShouldNotBe(appConfigHelper.GetAppConfigHash());

        // Quoting the computed hash yields appConfigNotModified
        (await InvokeHandlerAsync(handler, userId, permAuthKeyId, result.Hash))
            .ShouldBeOfType<TAppConfigNotModified>();

        // Changing phone number to Fragment +888 omits phone_country_iso2 and changes the hash
        user.SetupGet(u => u.PhoneNumber).Returns("88801234567");
        device.SetupGet(d => d.CallRequestsDisabled).Returns(false);
        aiTextService.SetupGet(a => a.IsEnabled).Returns(false);

        var updated = (await InvokeHandlerAsync(handler, userId, permAuthKeyId, result.Hash)).ShouldBeOfType<TAppConfig>();
        var updatedMap = ((TJsonObject)updated.Config).Value.OfType<TJsonObjectValue>().ToDictionary(v => v.Key, v => v.Value);
        updatedMap.ShouldNotContainKey("phone_country_iso2");
        updatedMap.ShouldNotContainKey("call_requests_disabled");
        updatedMap["summarize_enabled"].ShouldBeOfType<TJsonBool>().Value.ShouldBeFalse();
        updated.Hash.ShouldBe(appConfigHelper.GetAppConfigHash());
    }

    [Fact]
    public void MessageLengthHelper_enforces_4096_default_and_8192_premium()
    {
        Should.NotThrow(() => MessageLengthHelper.ValidateMessage(new string('a', 4096), isPremium: false));
        Should.Throw<RpcException>(() => MessageLengthHelper.ValidateMessage(new string('a', 4097), isPremium: false));
        Should.NotThrow(() => MessageLengthHelper.ValidateMessage(new string('a', 8192), isPremium: true));
        Should.Throw<RpcException>(() => MessageLengthHelper.ValidateMessage(new string('a', 8193), isPremium: true));
    }

    [Fact]
    public void AppConfigHelper_auto_derives_summarize_enabled_from_AiOptions_and_notifies_on_change()
    {
        var aiMonitor = new MutableOptionsMonitor<AiOptions>(new AiOptions
        {
            Enabled = true,
            BaseUrl = "https://sosun.xie.su",
            ApiKey = "test-api-key"
        });

        using var helper = new AppConfigHelper(aiOptionsMonitor: aiMonitor);
        GetConfigMap(helper)["summarize_enabled"].ShouldBeOfType<TJsonBool>().Value.ShouldBeTrue();
        var enabledHash = helper.GetAppConfigHash();

        var notifiedHashes = new List<int>();
        helper.ConfigChanged += h => notifiedHashes.Add(h);

        // Unchanged reload must not fire ConfigChanged
        helper.Reload();
        notifiedHashes.ShouldBeEmpty();

        // Disabling AI toggles summarize_enabled to false and fires ConfigChanged
        aiMonitor.Update(new AiOptions { Enabled = false, BaseUrl = "https://sosun.xie.su", ApiKey = "test-api-key" });
        GetConfigMap(helper)["summarize_enabled"].ShouldBeOfType<TJsonBool>().Value.ShouldBeFalse();
        helper.GetAppConfigHash().ShouldNotBe(enabledHash);
        notifiedHashes.Count.ShouldBe(1);
        notifiedHashes[0].ShouldBe(helper.GetAppConfigHash());

        // Missing ApiKey keeps summarize_enabled false and does not fire another ConfigChanged
        aiMonitor.Update(new AiOptions { Enabled = true, BaseUrl = "https://sosun.xie.su", ApiKey = "" });
        GetConfigMap(helper)["summarize_enabled"].ShouldBeOfType<TJsonBool>().Value.ShouldBeFalse();
        notifiedHashes.Count.ShouldBe(1);

        // Restoring ApiKey flips summarize_enabled back to true and fires ConfigChanged
        aiMonitor.Update(new AiOptions { Enabled = true, BaseUrl = "https://sosun.xie.su", ApiKey = "test-api-key" });
        GetConfigMap(helper)["summarize_enabled"].ShouldBeOfType<TJsonBool>().Value.ShouldBeTrue();
        helper.GetAppConfigHash().ShouldBe(enabledHash);
        notifiedHashes.Count.ShouldBe(2);
    }

    [Fact]
    public async Task AppConfigHelper_applies_env_configuration_overrides_and_explicit_override_beats_auto_ai()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                // Empty string leaves default untouched
                ["App:AppConfig:quote_length_max"] = "",
                // Individual typed overrides
                ["App:AppConfig:freeze_appeal_url"] = "https://testgram.xie.su/faq_spam",
                ["App:AppConfig:message_length_limit_premium"] = "16384",
                ["App:AppConfig:news_feed"] = "enabled",
                ["App:AppConfig:summarize_enabled"] = "false",
                ["App:AppConfig:whitelisted_domains"] = """["t.me","testgram.xie.su"]""",
                ["App:AppConfig:bot_allowed_suffixes"] = "bot, helper",
                ["App:AppConfig:stories_all_hidden"] = "1",
                // Removal sentinel
                ["App:AppConfig:test"] = "__REMOVE__",
                // Bulk OverridesJson (individual key above takes precedence over OverridesJson)
                ["App:AppConfig:OverridesJson"] = """{"freeze_appeal_url":"https://ignored.example","custom_feature_flag":true,"custom_limit":77,"youtube_pip":null}""",
                // Indexed array section
                ["App:AppConfig:agent_bot_ids:0"] = "12345",
                ["App:AppConfig:agent_bot_ids:1"] = "67890",
                // Meta keys must not be emitted into TL config
                ["App:AppConfig:BroadcastOnChange"] = "true",
                ["App:AppConfig:BroadcastDelaySeconds"] = "5"
            })
            .Build();

        var aiMonitor = new MutableOptionsMonitor<AiOptions>(new AiOptions
        {
            Enabled = true,
            BaseUrl = "https://sosun.xie.su",
            ApiKey = "valid-key"
        });

        using var helper = new AppConfigHelper(configuration: config, aiOptionsMonitor: aiMonitor);
        var map = GetConfigMap(helper);

        // Empty string left default 1024 untouched
        map["quote_length_max"].ShouldBeOfType<TJsonNumber>().Value.ShouldBe(1024);
        // Individual key won over OverridesJson
        map["freeze_appeal_url"].ShouldBeOfType<TJsonString>().Value.ShouldBe("https://testgram.xie.su/faq_spam");
        map["message_length_limit_premium"].ShouldBeOfType<TJsonNumber>().Value.ShouldBe(16384);
        map["news_feed"].ShouldBeOfType<TJsonString>().Value.ShouldBe("enabled");
        map["stories_all_hidden"].ShouldBeOfType<TJsonBool>().Value.ShouldBeTrue();
        map["whitelisted_domains"].ShouldBeOfType<TJsonArray>().Value.OfType<TJsonString>().Select(s => s.Value)
            .ShouldBe(["t.me", "testgram.xie.su"]);
        map["bot_allowed_suffixes"].ShouldBeOfType<TJsonArray>().Value.OfType<TJsonString>().Select(s => s.Value)
            .ShouldBe(["bot", "helper"]);
        map["agent_bot_ids"].ShouldBeOfType<TJsonArray>().Value.OfType<TJsonNumber>().Select(n => (long)n.Value)
            .ShouldBe([12345L, 67890L]);
        map["custom_feature_flag"].ShouldBeOfType<TJsonBool>().Value.ShouldBeTrue();
        map["custom_limit"].ShouldBeOfType<TJsonNumber>().Value.ShouldBe(77);
        map.ShouldNotContainKey("test");
        map.ShouldNotContainKey("youtube_pip");
        map.ShouldNotContainKey("OverridesJson");
        map.ShouldNotContainKey("BroadcastOnChange");
        map.ShouldNotContainKey("BroadcastDelaySeconds");

        // Explicit summarize_enabled=false wins over AiOptions.Enabled=true AND over GetAppConfigHandler fallback
        helper.HasExplicitOverride("summarize_enabled").ShouldBeTrue();
        map["summarize_enabled"].ShouldBeOfType<TJsonBool>().Value.ShouldBeFalse();

        var aiTextService = new Mock<IAiTextService>();
        aiTextService.SetupGet(a => a.IsEnabled).Returns(true);
        var handler = new GetAppConfigHandler(
            helper,
            Mock.Of<IEmojiSoundAppConfigBuilder>(),
            Mock.Of<ITranscriptionAppConfigBuilder>(),
            Mock.Of<IPremiumPurchaseGate>(),
            Mock.Of<IStarsPurchaseGate>(),
            Mock.Of<IStarsSubscriptionSuggestionService>(),
            Mock.Of<IUserAppService>(),
            Mock.Of<IDismissedSuggestionAppService>(),
            Mock.Of<IFactCheckService>(),
            null,
            aiTextService.Object);

        var rpcResult = (await InvokeHandlerAsync(handler, 0, 0, 0)).ShouldBeOfType<TAppConfig>();
        var rpcMap = ((TJsonObject)rpcResult.Config).Value.OfType<TJsonObjectValue>().ToDictionary(v => v.Key, v => v.Value);
        rpcMap["summarize_enabled"].ShouldBeOfType<TJsonBool>().Value.ShouldBeFalse();
    }

    [Fact]
    public void ServiceCollection_resolves_AppConfigHelper_with_configuration_and_AiOptions()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["App:Ai:Enabled"] = "true",
                ["App:Ai:BaseUrl"] = "https://sosun.xie.su",
                ["App:Ai:ApiKey"] = "di-key",
                ["App:AppConfig:freeze_appeal_url"] = "https://testgram.xie.su/faq_spam",
                ["App:AppConfig:summarize_enabled"] = ""
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.Configure<MyTelegramMessengerServerOptions>(config.GetSection("App"));
        services.Configure<AiOptions>(config.GetSection(AiOptions.SectionName));
        services.AddSingleton<IAppConfigHelper, AppConfigHelper>();
        services.AddSingleton(Mock.Of<IQueryProcessor>());
        services.AddSingleton(Mock.Of<ICommandBus>());
        services.AddSingleton(Mock.Of<IObjectMessageSender>());
        services.AddTransient<ChangeAuthorizationSettingsHandler>();

        using var provider = services.BuildServiceProvider();
        var helper = provider.GetRequiredService<IAppConfigHelper>();
        var map = ((TJsonObject)helper.GetAppConfig()).Value.OfType<TJsonObjectValue>()
            .ToDictionary(v => v.Key, v => v.Value);

        map["summarize_enabled"].ShouldBeOfType<TJsonBool>().Value.ShouldBeTrue();
        map["freeze_appeal_url"].ShouldBeOfType<TJsonString>().Value.ShouldBe("https://testgram.xie.su/faq_spam");

        provider.GetRequiredService<ChangeAuthorizationSettingsHandler>().ShouldNotBeNull();
    }

    [RequiresMongoDbFact]
    public async Task AppConfigBroadcastBackgroundService_broadcasts_once_per_hash_to_active_non_bot_users()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var devices = mongo.Database.GetCollection<BsonDocument>("eventflow-devicereadmodel");
        await devices.InsertManyAsync(
        [
            new BsonDocument { ["_id"] = "d1", ["UserId"] = 1001L, ["IsActive"] = true },
            new BsonDocument { ["_id"] = "d2", ["UserId"] = 1001L, ["IsActive"] = true }, // duplicate user
            new BsonDocument { ["_id"] = "d3", ["UserId"] = 1002L, ["IsActive"] = true },
            new BsonDocument { ["_id"] = "d4", ["UserId"] = 1003L, ["IsActive"] = false }, // inactive
            new BsonDocument { ["_id"] = "d5", ["UserId"] = MyTelegramConsts.BotUserInitId + 5, ["IsActive"] = true }, // bot
        ]);

        var pushedUsers = new List<long>();
        var sender = new Mock<IObjectMessageSender>();
        sender.Setup(s => s.PushMessageToPeerAsync(
                It.IsAny<Peer>(),
                It.Is<TUpdates>(u => u.Updates.Count == 1 && u.Updates[0] is TUpdateConfig),
                It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(),
                It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()))
            .Callback<Peer, TUpdates, long?, long?, long?, long?, int, int?, long, PushData?, List<long>?>(
                (peer, _, _, _, _, _, _, _, _, _, _) => pushedUsers.Add(peer.PeerId))
            .Returns(Task.CompletedTask);

        using var helper = new AppConfigHelper();
        var config = new ConfigurationBuilder().Build();
        var service = new AppConfigBroadcastBackgroundService(
            helper,
            mongo.Database,
            sender.Object,
            config,
            NullLogger<AppConfigBroadcastBackgroundService>.Instance);

        var hash1 = helper.GetAppConfigHash();
        (await service.BroadcastIfHashChangedAsync(hash1)).ShouldBe(2);
        pushedUsers.OrderBy(id => id).ShouldBe([1001L, 1002L]);

        // Re-running with the same hash (e.g. unchanged restart) must not re-broadcast
        pushedUsers.Clear();
        (await service.BroadcastIfHashChangedAsync(hash1)).ShouldBe(0);
        pushedUsers.ShouldBeEmpty();

        // A new hash broadcasts again
        var hash2 = unchecked(hash1 + 1);
        (await service.BroadcastIfHashChangedAsync(hash2)).ShouldBe(2);
        pushedUsers.OrderBy(id => id).ShouldBe([1001L, 1002L]);
    }

    [Fact]
    public async Task ChangeAuthorizationSettingsHandler_pushes_updateConfig_to_affected_session_when_call_requests_disabled_changes()
    {
        const long userId = 55501L;
        const long targetPermAuthKeyId = 888999L;

        var device = new Mock<IDeviceReadModel>();
        device.SetupGet(d => d.IsActive).Returns(true);
        device.SetupGet(d => d.UserId).Returns(userId);
        device.SetupGet(d => d.PermAuthKeyId).Returns(targetPermAuthKeyId);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(q => q.ProcessAsync(It.IsAny<GetDeviceByAuthKeyIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(device.Object);
        var commandBus = new Mock<ICommandBus>();
        var sender = new Mock<IObjectMessageSender>();

        var handler = new ChangeAuthorizationSettingsHandler(queryProcessor.Object, commandBus.Object, sender.Object);

        var input = new Mock<IRequestInput>(MockBehavior.Loose);
        input.SetupGet(i => i.UserId).Returns(userId);
        input.SetupGet(i => i.PermAuthKeyId).Returns(targetPermAuthKeyId);

        var method = typeof(ChangeAuthorizationSettingsHandler).GetMethod("HandleCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // With CallRequestsDisabled set -> pushes TUpdateConfig only to targetPermAuthKeyId
        await (Task<IBool>)method.Invoke(handler, [input.Object, new RequestChangeAuthorizationSettings
        {
            Hash = 0,
            CallRequestsDisabled = true
        }])!;

        sender.Verify(s => s.PushMessageToPeerAsync(
            It.Is<Peer>(p => p.PeerType == PeerType.User && p.PeerId == userId),
            It.Is<TUpdates>(u => u.Updates.Count == 1 && u.Updates[0] is TUpdateConfig),
            null, null, null, targetPermAuthKeyId, 0, null, 0, null, null), Times.Once);

        // Without CallRequestsDisabled -> no TUpdateConfig push
        sender.Reset();
        await (Task<IBool>)method.Invoke(handler, [input.Object, new RequestChangeAuthorizationSettings
        {
            Hash = 0,
            EncryptedRequestsDisabled = true
        }])!;

        sender.Verify(s => s.PushMessageToPeerAsync(
            It.IsAny<Peer>(),
            It.IsAny<TUpdates>(),
            It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(),
            It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()), Times.Never);
    }

    [Fact]
    public void AppConfigHelper_auto_derives_translation_and_withdrawal_switches_from_ServerOptions()
    {
        var serverMonitor = new MutableOptionsMonitor<MyTelegramMessengerServerOptions>(new MyTelegramMessengerServerOptions
        {
            Translation = new TranslationConfig { Enabled = false, ApiKey = "" },
            Stars = new StarsConfig { WithdrawalUrl = "" }
        });

        using var helper = new AppConfigHelper(optionsMonitor: serverMonitor);
        var map = GetConfigMap(helper);
        map["translations_manual_enabled"].ShouldBeOfType<TJsonString>().Value.ShouldBe("disabled");
        map["translations_auto_enabled"].ShouldBeOfType<TJsonString>().Value.ShouldBe("disabled");
        map["channel_revenue_withdrawal_enabled"].ShouldBeOfType<TJsonBool>().Value.ShouldBeFalse();

        serverMonitor.Update(new MyTelegramMessengerServerOptions
        {
            Translation = new TranslationConfig { Enabled = true, ApiKey = "deepl-key" },
            Stars = new StarsConfig { WithdrawalUrl = "https://withdraw.example/{tx_id}" }
        });

        map = GetConfigMap(helper);
        map["translations_manual_enabled"].ShouldBeOfType<TJsonString>().Value.ShouldBe("enabled");
        map["translations_auto_enabled"].ShouldBeOfType<TJsonString>().Value.ShouldBe("enabled");
        map["channel_revenue_withdrawal_enabled"].ShouldBeOfType<TJsonBool>().Value.ShouldBeTrue();
    }

    [Fact]
    public async Task Enforced_limits_respect_custom_AppConfig_overrides()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["App:AppConfig:message_length_limit_default"] = "50",
                ["App:AppConfig:message_length_limit_premium"] = "80",
                ["App:AppConfig:caption_length_limit_default"] = "20",
                ["App:AppConfig:caption_length_limit_premium"] = "40",
                ["App:AppConfig:quote_length_max"] = "15",
                ["App:AppConfig:todo_title_length_max"] = "10",
                ["App:AppConfig:todo_item_length_max"] = "8",
                ["App:AppConfig:todo_items_max"] = "2",
                ["App:AppConfig:factcheck_length_limit"] = "12",
                ["App:AppConfig:contact_note_length_limit"] = "6",
                ["App:AppConfig:stargifts_message_length_max"] = "9",
                ["App:AppConfig:stars_stargift_resale_amount_min"] = "250",
                ["App:AppConfig:stars_stargift_resale_commission_permille"] = "750",
                ["App:AppConfig:stars_suggested_post_amount_min"] = "20",
                ["App:AppConfig:stars_suggested_post_amount_max"] = "500",
                ["App:AppConfig:stars_suggested_post_commission_permille"] = "900",
                ["App:AppConfig:stars_subscription_amount_max"] = "300",
                ["App:AppConfig:story_expire_period"] = "43200",
                ["App:AppConfig:stories_posting"] = "premium",
                ["App:AppConfig:stories_albums_limit"] = "7",
                ["App:AppConfig:stories_album_stories_limit"] = "25",
                ["App:AppConfig:channel_profile_bg_icon_level_min"] = "8",
                ["App:AppConfig:channel_profile_color_level_min"] = "9",
                ["App:AppConfig:channel_color_level_min"] = "4",
                ["App:AppConfig:group_profile_bg_icon_level_min"] = "6",
                ["App:AppConfig:summarize_enabled"] = "false",
                ["App:AppConfig:aicompose_tone_prompt_length_max"] = "10",
                ["App:AppConfig:stars_purchase_blocked"] = "true",
                ["App:AppConfig:premium_purchase_blocked"] = "true",
            })
            .Build();

        using var helper = new AppConfigHelper(configuration: config);

        // Messages, captions, quotes
        Should.NotThrow(() => MessageLengthHelper.ValidateMessage(new string('a', 50), false, helper));
        Should.Throw<RpcException>(() => MessageLengthHelper.ValidateMessage(new string('a', 51), false, helper));
        Should.NotThrow(() => MessageLengthHelper.ValidateMessage(new string('a', 80), true, helper));
        Should.Throw<RpcException>(() => MessageLengthHelper.ValidateMessage(new string('a', 81), true, helper));
        Should.NotThrow(() => MessageLengthHelper.ValidateCaption(new string('a', 20), false, helper));
        Should.Throw<RpcException>(() => MessageLengthHelper.ValidateCaption(new string('a', 21), false, helper));
        Should.NotThrow(() => MessageLengthHelper.ValidateCaption(new string('a', 40), true, helper));
        Should.Throw<RpcException>(() => MessageLengthHelper.ValidateCaption(new string('a', 41), true, helper));
        Should.NotThrow(() => MessageLengthHelper.ValidateQuote(new TInputReplyToMessage { QuoteText = new string('q', 15) }, helper));
        Should.Throw<RpcException>(() => MessageLengthHelper.ValidateQuote(new TInputReplyToMessage { QuoteText = new string('q', 16) }, helper));

        // Fast-path guard must use Math.Min(default, premium) even if premium < default in .env
        using var invertedHelper = new AppConfigHelper(configuration: new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["App:AppConfig:message_length_limit_default"] = "4096",
                ["App:AppConfig:message_length_limit_premium"] = "500",
                ["App:AppConfig:caption_length_limit_default"] = "1024",
                ["App:AppConfig:caption_length_limit_premium"] = "250"
            }).Build());
        MessageLengthHelper.GetFastPathMessageLimit(invertedHelper).ShouldBe(500);
        MessageLengthHelper.GetFastPathCaptionLimit(invertedHelper).ShouldBe(250);

        // Todo lists
        var validTodo = new TTodoList
        {
            Title = new TTextWithEntities { Text = "1234567890", Entities = [] },
            List = [new TTodoItem { Id = 1, Title = new TTextWithEntities { Text = "12345678", Entities = [] } }]
        };
        Should.NotThrow(() => TodoListHelper.ValidateTodoList(validTodo, helper));
        var tooLongTitle = new TTodoList
        {
            Title = new TTextWithEntities { Text = "12345678901", Entities = [] },
            List = validTodo.List
        };
        Should.Throw<RpcException>(() => TodoListHelper.ValidateTodoList(tooLongTitle, helper));
        var tooManyItems = new TTodoList
        {
            Title = validTodo.Title,
            List =
            [
                new TTodoItem { Id = 1, Title = new TTextWithEntities { Text = "a", Entities = [] } },
                new TTodoItem { Id = 2, Title = new TTextWithEntities { Text = "b", Entities = [] } },
                new TTodoItem { Id = 3, Title = new TTextWithEntities { Text = "c", Entities = [] } }
            ]
        };
        Should.Throw<RpcException>(() => TodoListHelper.ValidateTodoList(tooManyItems, helper));

        // FactCheck & ContactNote
        Should.NotThrow(() => FactCheckHelper.PrepareFactCheckText(new TTextWithEntities { Text = new string('f', 12), Entities = [] }, helper));
        Should.Throw<RpcException>(() => FactCheckHelper.PrepareFactCheckText(new TTextWithEntities { Text = new string('f', 13), Entities = [] }, helper));
        ContactNoteHelper.Normalize(new TTextWithEntities { Text = "abcdefghij", Entities = [] }, helper).Text.ShouldBe("abcdef");

        // StarGiftLimits & SuggestedPostHelper & ChatInviteSubscriptionPricing
        StarGiftLimits.GetMessageLengthMax(helper).ShouldBe(9);
        StarGiftLimits.GetResaleStarsMin(helper).ShouldBe(250);
        StarGiftLimits.SellerShare(1000, ton: false, helper).ShouldBe(750);
        Should.Throw<RpcException>(() => SuggestedPostHelper.ValidatePriceOrThrow(new TStarsAmount { Amount = 19 }, helper));
        Should.NotThrow(() => SuggestedPostHelper.ValidatePriceOrThrow(new TStarsAmount { Amount = 20 }, helper));
        Should.Throw<RpcException>(() => SuggestedPostHelper.ValidatePriceOrThrow(new TStarsAmount { Amount = 501 }, helper));
        SuggestedPostHelper.CalculateNetProceeds("XTR", 100, helper).NetWhole.ShouldBe(90);
        Should.NotThrow(() => ChatInviteSubscriptionPricing.Validate(new TStarsSubscriptionPricing { Period = ChatInviteSubscriptionPricing.MonthlyPeriod, Amount = 300 }, true, false, null, helper));
        Should.Throw<RpcException>(() => ChatInviteSubscriptionPricing.Validate(new TStarsSubscriptionPricing { Period = ChatInviteSubscriptionPricing.MonthlyPeriod, Amount = 301 }, true, false, null, helper));

        // StoryConfigProvider & PeerColorPaletteProvider
        var storyConfig = new StoryConfigProvider(helper);
        storyConfig.GetExpirePeriod().ShouldBe(43200);
        storyConfig.IsPostingAllowed(isPremium: false).ShouldBeFalse();
        storyConfig.IsPostingAllowed(isPremium: true).ShouldBeTrue();
        storyConfig.GetAlbumsLimit().ShouldBe(7);
        storyConfig.GetAlbumStoriesLimit().ShouldBe(25);

        var palette = new PeerColorPaletteProvider(helper);
        palette.GetOption(7, false)!.ChannelMinLevel.ShouldBe(4);
        palette.GetProfileColorOptions()[0].ChannelMinLevel.ShouldBe(9);
        palette.GetProfileColorOptions()[0].GroupMinLevel.ShouldBe(6);

        // Global stars_purchase_blocked / premium_purchase_blocked gates
        var starsGate = new StarsPurchaseGate(Mock.Of<MongoDB.Driver.IMongoDatabase>(), helper);
        (await starsGate.IsBlockedAsync(42)).ShouldBeTrue();
        var premiumGate = new PremiumPurchaseGate(Mock.Of<MongoDB.Driver.IMongoDatabase>(), helper);
        (await premiumGate.IsBlockedAsync(42)).ShouldBeTrue();

        // SummarizeTextHandler & ComposeMessageWithAIHandler honor AppConfig gates/limits
        var aiTextService = new Mock<IAiTextService>();
        aiTextService.SetupGet(a => a.IsEnabled).Returns(true);
        var summarizeHandler = new SummarizeTextHandler(
            Mock.Of<IAiMessageAccess>(), aiTextService.Object, Mock.Of<MyTelegram.Messenger.Converters.ConverterServices.IMessageConverterService>(), helper, Mock.Of<MyTelegram.Messenger.Services.Translation.ITranslationCache>());
        var reqInput = new Mock<IRequestInput>(MockBehavior.Loose);
        var sumMethod = typeof(SummarizeTextHandler).GetMethod("HandleCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var sumEx = await Should.ThrowAsync<RpcException>(() =>
            (Task<ITextWithEntities>)sumMethod.Invoke(summarizeHandler, [reqInput.Object, new MyTelegram.Schema.Messages.RequestSummarizeText { Peer = new TInputPeerSelf(), Id = 1 }])!);
        sumEx.Message.ShouldBe("FEATURE_DISABLED");

        var composeHandler = new ComposeMessageWithAIHandler(aiTextService.Object, Mock.Of<IAiComposeTones>(), helper, Mock.Of<IAiEditorQuota>());
        var composeMethod = typeof(ComposeMessageWithAIHandler).GetMethod("HandleCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var composeEx = await Should.ThrowAsync<RpcException>(() =>
            (Task<MyTelegram.Schema.Messages.IComposedMessageWithAI>)composeMethod.Invoke(composeHandler, [reqInput.Object, new MyTelegram.Schema.Messages.RequestComposeMessageWithAI
            {
                Text = new TTextWithEntities { Text = "hello", Entities = [] },
                Tone = new TInputAiComposeToneSingleUse { CustomPrompt = new string('p', 11) }
            }])!);
        composeEx.Message.ShouldBe(RpcErrors.RpcErrors400.InputTextTooLong.Message);
    }

    private static Dictionary<string, IJSONValue> GetConfigMap(IAppConfigHelper helper) =>
        ((TJsonObject)helper.GetAppConfig()).Value
            .OfType<TJsonObjectValue>()
            .ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal);

    private sealed class MutableOptionsMonitor<T>(T initial) : IOptionsMonitor<T>
    {
        private readonly List<Action<T, string?>> _listeners = [];
        public T CurrentValue { get; private set; } = initial;
        public T Get(string? name) => CurrentValue;

        public IDisposable OnChange(Action<T, string?> listener)
        {
            _listeners.Add(listener);
            return new Subscription(() => _listeners.Remove(listener));
        }

        public void Update(T next)
        {
            CurrentValue = next;
            foreach (var listener in _listeners.ToArray())
            {
                listener(next, Microsoft.Extensions.Options.Options.DefaultName);
            }
        }

        private sealed class Subscription(Action dispose) : IDisposable
        {
            public void Dispose() => dispose();
        }
    }

    private static async Task<IAppConfig> InvokeHandlerAsync(GetAppConfigHandler handler, long userId, long permAuthKeyId, int hash)
    {
        var input = new Mock<IRequestInput>(MockBehavior.Loose);
        input.SetupGet(i => i.UserId).Returns(userId);
        input.SetupGet(i => i.PermAuthKeyId).Returns(permAuthKeyId);

        var method = typeof(GetAppConfigHandler).GetMethod("HandleCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task<IAppConfig>)method.Invoke(handler, [input.Object, new RequestGetAppConfig { Hash = hash }])!;
        return await task;
    }
}
