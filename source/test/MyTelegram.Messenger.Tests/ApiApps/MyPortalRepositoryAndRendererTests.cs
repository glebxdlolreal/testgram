extern alias MyPortal;

using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using Moq;
using MyPortal::MyTelegram.MyPortal;
using MyPortal::MyTelegram.MyPortal.Services;
using MyPortal::MyTelegram.MyPortal.Views;
using MyTelegram.ApiApps;
using MyTelegram.Core;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Tests.Stats;
using StackExchange.Redis;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace MyTelegram.Messenger.Tests.ApiApps;

public class MyPortalRepositoryAndRendererTests
{
    [Fact]
    public void SecretProtector_encrypts_decrypts_and_rejects_tampered_ciphertext()
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var protector = new SecretProtector(
            MsOptions.Create(new PortalOptions { EncryptionKeyBase64 = key }),
            NullLogger<SecretProtector>.Instance);

        var cipher = protector.Encrypt("{\"type\":\"service_account\",\"private_key\":\"secret\"}");
        cipher.ShouldNotContain("service_account");
        protector.Decrypt(cipher).ShouldBe("{\"type\":\"service_account\",\"private_key\":\"secret\"}");

        var bytes = Convert.FromBase64String(cipher);
        bytes[^1] ^= 0xFF;
        Should.Throw<CryptographicException>(() => protector.Decrypt(Convert.ToBase64String(bytes)));
    }

    [RequiresMongoDbFact]
    public async Task PortalAppRepository_creates_updates_enforces_limits_and_manages_push_creds()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var published = new List<int>();
        var eventBus = new Mock<IEventBus>();
        eventBus
            .Setup(x => x.PublishAsync(It.IsAny<ApiAppCacheInvalidatedEvent>(), It.IsAny<string?>()))
            .Callback<ApiAppCacheInvalidatedEvent, string?>((e, _) => published.Add(e.ApiId))
            .Returns(Task.CompletedTask);

        var protector = new SecretProtector(
            MsOptions.Create(new PortalOptions { EncryptionKeyBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }),
            NullLogger<SecretProtector>.Instance);

        var repo = new PortalAppRepository(mongo.Database, eventBus.Object, protector, NullLogger<PortalAppRepository>.Instance);
        await repo.EnsureIndexesAsync();

        // Reject forbidden word "Telegram"
        var badTitle = await repo.CreateAsync(2010001, "My Telegram App", "myclient1", "", "bot", "");
        badTitle.Ok.ShouldBeFalse();
        badTitle.ErrorField.ShouldBe("app_title");

        // Create valid app
        var created = await repo.CreateAsync(2010001, "My Cool Client", "mycoolapp", "https://example.com", "bot", "Testing");
        created.Ok.ShouldBeTrue();
        created.App.ShouldNotBeNull();
        created.App.ApiId.ShouldBeGreaterThanOrEqualTo((int)ApiAppConsts.InitialAllocatedApiId);
        created.App.ApiHash.Length.ShouldBe(32);
        created.App.Platform.ShouldBe("bot");
        published.ShouldContain(created.App.ApiId);

        // Enforce 1 app per account
        var second = await repo.CreateAsync(2010001, "Second Client", "secondapp", "", "desktop", "");
        second.Ok.ShouldBeFalse();

        // Enforce unique shortname across accounts
        var dupShort = await repo.CreateAsync(2010002, "Other Client", "MyCoolApp", "", "desktop", "");
        dupShort.Ok.ShouldBeFalse();
        dupShort.ErrorField.ShouldBe("app_shortname");

        // Update title & shortname
        var updated = await repo.UpdateAsync(2010001, "Renamed Client", "renamedapp");
        updated.Ok.ShouldBeTrue();
        updated.App!.Title.ShouldBe("Renamed Client");
        updated.App.ShortName.ShouldBe("renamedapp");

        // Save FCM JSON
        var fcmJson = """{"type":"service_account","project_id":"proj-123","client_email":"bot@proj-123.iam.gserviceaccount.com","private_key":"-----BEGIN PRIVATE KEY-----\nabc\n-----END PRIVATE KEY-----\n"}""";
        var fcmOk = await repo.SaveFcmAsync(2010001, "key.json", fcmJson);
        fcmOk.Ok.ShouldBeTrue();
        fcmOk.App!.Fcm.ShouldNotBeNull();
        fcmOk.App.Fcm!.Project.ShouldBe("proj-123");

        // Reject invalid FCM JSON
        var fcmBad = await repo.SaveFcmAsync(2010001, "bad.json", """{"type":"user"}""");
        fcmBad.Ok.ShouldBeFalse();

        // Save WNS credentials
        var wnsOk = await repo.SaveWnsAsync(2010001, "ms-app://S-1-15-2-1-2-3-4-5-6-7", "SuperSecretValue123");
        wnsOk.Ok.ShouldBeTrue();
        wnsOk.App!.Wns!.Sid.ShouldBe("ms-app://S-1-15-2-1-2-3-4-5-6-7");

        // Delete FCM & WNS
        (await repo.DeleteFcmAsync(2010001)).App!.Fcm.ShouldBeNull();
        (await repo.DeleteWnsAsync(2010001)).App!.Wns.ShouldBeNull();
    }

    [Fact]
    public void PortalHtmlRenderer_renders_all_pages_and_escapes_html()
    {
        var monitor = new Mock<IOptionsMonitor<PortalOptions>>();
        monitor.Setup(x => x.CurrentValue).Returns(new PortalOptions
        {
            BrandName = "Testgram",
            CoreTitle = "Testgram Core",
            PublicDomain = "mytestgram.xie.su",
            MtprotoServers =
            [
                new MtprotoServerOption { Name = "Test configuration", Address = "5.231.230.95:20443", DcLabel = "DC 2", Protocol = "MTProto 2.0", OpenByDefault = true }
            ]
        });

        var renderer = new PortalHtmlRenderer(monitor.Object);
        var session = new PortalSession("tok", 2010001, "79968980414", "Gleb", "Teserr", "csrf123", 1700000000);

        var authHtml = renderer.RenderAuthPage("/apps");
        authHtml.ShouldContain("Sign in to Testgram Core");
        authHtml.ShouldContain("MyCountries");
        authHtml.ShouldContain("\"/apps\"");

        var homeHtml = renderer.RenderHomePage(session);
        homeHtml.ShouldContain("Your Testgram Core");
        homeHtml.ShouldContain("/apps");
        homeHtml.ShouldContain("/delete");
        homeHtml.ShouldContain("/auth/logout");

        var createHtml = renderer.RenderCreateAppPage(session);
        createHtml.ShouldContain("app_create_form");
        createHtml.ShouldContain("value=\"bot\"");

        var app = new PortalAppRecord(10000001, "0123456789abcdef0123456789abcdef", 2010001, "<script>alert(1)</script>", "safeapp", "https://example.com", "bot", "", 1700000000, 1700000000, null, new PortalWnsMeta("ms-app://S-1-15-2-1-2-3-4-5-6-7"));
        var configHtml = renderer.RenderAppConfigPage(session, app, "{\"fcm\":false,\"wns\":{\"sid\":\"ms-app://S-1-15-2-1-2-3-4-5-6-7\"}}", "-----BEGIN RSA PUBLIC KEY-----\nTEST\n-----END RSA PUBLIC KEY-----");
        configHtml.ShouldNotContain("<script>alert(1)</script>");
        configHtml.ShouldContain("&lt;script&gt;alert(1)&lt;/script&gt;");
        configHtml.ShouldContain("api_hash_value");
        configHtml.ShouldContain("5.231.230.95:20443");

        var wnsHtml = renderer.RenderWnsPage(session, app, "{}");
        wnsHtml.ShouldContain("data-sealed=\"\"");

        var deleteHtml = renderer.RenderDeletePage(session);
        deleteHtml.ShouldContain("deactivate_phone_form");
        deleteHtml.ShouldContain("+79968980414");
    }

    [RequiresMongoDbFact]
    public async Task PortalAuthService_sends_verifies_locks_out_and_manages_sessions()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await mongo.Database.GetCollection<BsonDocument>("eventflow-userreadmodel").InsertOneAsync(new BsonDocument
        {
            ["_id"] = "user-2010001",
            ["UserId"] = 2010001L,
            ["PhoneNumber"] = "79968980414",
            ["FirstName"] = "Gleb",
            ["LastName"] = "Teserr",
            ["Bot"] = false,
            ["IsDeleted"] = BsonNull.Value
        });

        var store = new ConcurrentDictionary<string, string>();
        var counters = new ConcurrentDictionary<string, long>();
        var redisDb = new Mock<IDatabase>();
        redisDb.Setup(x => x.StringIncrementAsync(It.IsAny<RedisKey>(), It.IsAny<long>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey k, long v, CommandFlags _) => counters.AddOrUpdate(k.ToString(), v, (_, cur) => cur + v));
        redisDb.Setup(x => x.KeyExpireAsync(It.IsAny<RedisKey>(), It.IsAny<TimeSpan?>(), It.IsAny<ExpireWhen>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(true);
        redisDb.Setup(x => x.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey k, RedisValue v, TimeSpan? _, bool _, When _, CommandFlags _) => { store[k.ToString()] = v.ToString(); return true; });
        redisDb.Setup(x => x.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey k, RedisValue v, TimeSpan? _, When _, CommandFlags _) => { store[k.ToString()] = v.ToString(); return true; });
        redisDb.Setup(x => x.StringGetAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey k, CommandFlags _) => store.TryGetValue(k.ToString(), out var v) ? (RedisValue)v : RedisValue.Null);
        redisDb.Setup(x => x.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey k, CommandFlags _) => store.TryRemove(k.ToString(), out string? _));
        redisDb.Setup(x => x.KeyTimeToLiveAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(TimeSpan.FromMinutes(5));

        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(x => x.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(redisDb.Object);

        WebPortalLoginCodeRequestedEvent? lastCodeEvent = null;
        var eventBus = new Mock<IEventBus>();
        eventBus.Setup(x => x.PublishAsync(It.IsAny<WebPortalLoginCodeRequestedEvent>(), It.IsAny<string?>()))
            .Callback<WebPortalLoginCodeRequestedEvent, string?>((e, _) => lastCodeEvent = e)
            .Returns(Task.CompletedTask);

        var waiter = new Mock<IPortalCommandWaiter>();
        waiter.Setup(x => x.WaitForResultAsync(It.IsAny<Guid>(), It.IsAny<Func<Task>>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, Func<Task> publish, CancellationToken _) =>
            {
                await publish();
                return "ok";
            });

        var options = new Mock<IOptionsMonitor<PortalOptions>>();
        options.Setup(x => x.CurrentValue).Returns(new PortalOptions
        {
            BrandName = "Testgram",
            PublicDomain = "mytestgram.xie.su",
            MaxCodeVerifyAttempts = 2,
            SendCodeRateLimitPer15Min = 5
        });

        var svc = new PortalAuthService(
            mongo.Database,
            redis.Object,
            eventBus.Object,
            waiter.Object,
            options.Object,
            NullLogger<PortalAuthService>.Instance);

        // Unregistered number rejected with 400
        var unregistered = await svc.SendLoginCodeAsync("+12232143379", "127.0.0.1", "en");
        unregistered.Ok.ShouldBeFalse();
        unregistered.StatusCode.ShouldBe(400);

        // Registered number succeeds and emits 11-char base64url code
        var sent = await svc.SendLoginCodeAsync("+79968980414", "127.0.0.1", "ru");
        sent.Ok.ShouldBeTrue();
        sent.RandomHash.ShouldNotBeNullOrEmpty();
        lastCodeEvent.ShouldNotBeNull();
        lastCodeEvent!.UserId.ShouldBe(2010001L);
        lastCodeEvent.Code.Length.ShouldBe(11);
        lastCodeEvent.Domain.ShouldBe("mytestgram.xie.su");

        // Wrong code fails once with field="password"
        var bad = await svc.VerifyLoginCodeAsync("+79968980414", sent.RandomHash, "wrongcode00");
        bad.Ok.ShouldBeFalse();
        bad.ErrorField.ShouldBe("password");

        // Valid code creates session and invalidates challenge
        var good = await svc.VerifyLoginCodeAsync("+79968980414", sent.RandomHash, lastCodeEvent.Code);
        good.Ok.ShouldBeTrue();
        good.Session.ShouldNotBeNull();
        good.Session!.UserId.ShouldBe(2010001L);

        // Replay of used challenge fails
        var replay = await svc.VerifyLoginCodeAsync("+79968980414", sent.RandomHash, lastCodeEvent.Code);
        replay.Ok.ShouldBeFalse();

        // Session lookup returns live user and revoke removes it
        var active = await svc.GetSessionAsync(good.Session.Token);
        active.ShouldNotBeNull();
        active!.Initials.ShouldBe("GT");
        await svc.RevokeSessionAsync(good.Session.Token);
        (await svc.GetSessionAsync(good.Session.Token)).ShouldBeNull();
    }

    [Fact]
    public async Task PortalAccountDeletionService_maps_command_results_and_revokes_session()
    {
        var eventBus = new Mock<IEventBus>();
        eventBus.Setup(x => x.PublishAsync(It.IsAny<WebPortalDeleteAccountRequestedEvent>(), It.IsAny<string?>()))
            .Returns(Task.CompletedTask);
        var authService = new Mock<IPortalAuthService>();
        var waiter = new Mock<IPortalCommandWaiter>();
        var session = new PortalSession("tok123", 2010099, "12232143379", "Test", "User", "csrf", 1700000000);

        waiter.Setup(x => x.WaitForResultAsync(It.IsAny<Guid>(), It.IsAny<Func<Task>>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, Func<Task> p, CancellationToken _) => { await p(); return "error:PROTECTED_ACCOUNT"; });

        var svc = new PortalAccountDeletionService(eventBus.Object, waiter.Object, authService.Object, NullLogger<PortalAccountDeletionService>.Instance);
        var forbidden = await svc.DeleteAccountAsync(session, "bye");
        forbidden.Ok.ShouldBeFalse();
        forbidden.StatusCode.ShouldBe(403);
        authService.Verify(x => x.RevokeSessionAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);

        waiter.Setup(x => x.WaitForResultAsync(It.IsAny<Guid>(), It.IsAny<Func<Task>>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, Func<Task> p, CancellationToken _) => { await p(); return "ok"; });

        var ok = await svc.DeleteAccountAsync(session, "testing");
        ok.Ok.ShouldBeTrue();
        ok.StatusCode.ShouldBe(200);
        authService.Verify(x => x.RevokeSessionAsync("tok123", It.IsAny<CancellationToken>()), Times.Once);
    }
}
