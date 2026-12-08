using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.ApiApps;
using MyTelegram.Messenger;
using MyTelegram.Messenger.Services.ApiApps;
using MyTelegram.Messenger.Tests.Stats;

namespace MyTelegram.Messenger.Tests.ApiApps;

public class ApiAppServiceAndValidatorTests
{
    [Theory]
    [InlineData("My App", null)]
    [InlineData("Cool Client 2026", null)]
    [InlineData("abc", "At least 5 characters")]
    [InlineData("   ab   ", "At least 5 characters")]
    [InlineData("My Telegram Client", "Can\u2019t contain the word \u201cTelegram\u201d")]
    [InlineData("Tele gram Bot", "Can\u2019t contain the word \u201cTelegram\u201d")]
    public void ValidateTitle_enforces_rules(string title, string? expectedError)
    {
        ApiAppValidator.ValidateTitle(title).ShouldBe(expectedError);
    }

    [Theory]
    [InlineData("myclient", null)]
    [InlineData("My App 123", null)]
    [InlineData("ab", "5\u201332 characters: latin letters, digits and spaces")]
    [InlineData("bad_name!", "5\u201332 characters: latin letters, digits and spaces")]
    [InlineData("кириллица", "5\u201332 characters: latin letters, digits and spaces")]
    [InlineData("mytelegramapp", "Can\u2019t contain the word \u201cTelegram\u201d")]
    public void ValidateShortName_enforces_rules(string shortName, string? expectedError)
    {
        ApiAppValidator.ValidateShortName(shortName).ShouldBe(expectedError);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("https://", null)]
    [InlineData("https://example.com/app", null)]
    [InlineData("http://example.com", "Starts with https://")]
    [InlineData("https://127.0.0.1/test", "Use a domain name, not an IP address")]
    [InlineData("https://user:pass@example.com", "No login or password in the address")]
    [InlineData("https://localhost", "Add a domain, e.g. example.com")]
    [InlineData("https://example.com/has space", "No spaces in the address")]
    public void ValidateUrl_enforces_rules(string url, string? expectedError)
    {
        ApiAppValidator.ValidateUrl(url).ShouldBe(expectedError);
    }

    [Theory]
    [InlineData("ms-app://S-1-15-2-1-2-3-4-5-6-7", null)]
    [InlineData("ms-app://S-1-15-2-1-2-3", "Needs 7 numbers after ms-app://S-1-15-2- (has 3)")]
    [InlineData("invalid-sid", "Starts with ms-app://S-1-15-2-")]
    public void ValidateWnsPackageSid_enforces_rules(string sid, string? expectedError)
    {
        ApiAppValidator.ValidateWnsPackageSid(sid).ShouldBe(expectedError);
    }

    [RequiresMongoDbFact]
    public async Task Official_apps_seed_and_validate_correctly()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var service = CreateService(mongo.Database);
        await service.EnsureInitializedAndSeededAsync();

        // Official Testgram Android (4) and Desktop (17349) pass both login and sign-up.
        var android = await service.ValidateAuthAppAsync(4, "014b35b6184100b085b0d0572f9b5103", requireSignUpPermission: true);
        android.ShouldNotBeNull();
        android.IsOfficial.ShouldBeTrue();
        android.Title.ShouldBe("Testgram Android");

        var desktop = await service.ValidateAuthAppAsync(17349, "344583e45741c457fe1862106095a5eb", requireSignUpPermission: true);
        desktop.ShouldNotBeNull();
        desktop.IsOfficial.ShouldBeTrue();

        // Wrong hash -> API_ID_INVALID
        var wrongHash = await Should.ThrowAsync<RpcException>(() =>
            service.ValidateAuthAppAsync(4, "00000000000000000000000000000000"));
        wrongHash.RpcError.ErrorCode.ShouldBe(400);
        wrongHash.RpcError.Message.ShouldBe("API_ID_INVALID");

        // Unknown api_id -> API_ID_INVALID
        var unknown = await Should.ThrowAsync<RpcException>(() =>
            service.ValidateAuthAppAsync(99999999, "014b35b6184100b085b0d0572f9b5103"));
        unknown.RpcError.Message.ShouldBe("API_ID_INVALID");

        // Non-positive api_id -> CONNECTION_API_ID_INVALID on initConnection
        var badConn = await Should.ThrowAsync<RpcException>(() =>
            service.ValidateConnectionApiIdAsync(0));
        badConn.RpcError.Message.ShouldBe("CONNECTION_API_ID_INVALID");
    }

    [RequiresMongoDbFact]
    public async Task Unofficial_app_allows_login_but_rejects_signup_with_PHONE_NUMBER_APP_SIGNUP_FORBIDDEN()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var service = CreateService(mongo.Database, allowUnofficialSignUp: false);
        await service.EnsureInitializedAndSeededAsync();

        await mongo.Database.GetCollection<BsonDocument>(ApiAppConsts.CollectionName).InsertOneAsync(new BsonDocument
        {
            ["_id"] = "app-10000001",
            ["ApiId"] = 10000001,
            ["ApiHash"] = "abcdef0123456789abcdef0123456789",
            ["OwnerUserId"] = 2010001L,
            ["Title"] = "My Custom Client",
            ["ShortName"] = "mycustomclient",
            ["ShortNameNormalized"] = "mycustomclient",
            ["Platform"] = "desktop",
            ["IsOfficial"] = false,
            ["CanSignUp"] = false,
            ["IsPublishedFlood"] = false,
            ["IsRevoked"] = false,
            ["CreatedAt"] = 1700000000L,
            ["UpdatedAt"] = 1700000000L
        });

        // Login succeeds
        var loginApp = await service.ValidateAuthAppAsync(10000001, "abcdef0123456789abcdef0123456789", requireSignUpPermission: false);
        loginApp.ShouldNotBeNull();
        loginApp.IsOfficial.ShouldBeFalse();

        // Sign-up rejected with PHONE_NUMBER_APP_SIGNUP_FORBIDDEN
        var signupEx = await Should.ThrowAsync<RpcException>(() =>
            service.ValidateAuthAppAsync(10000001, "abcdef0123456789abcdef0123456789", requireSignUpPermission: true));
        signupEx.RpcError.ErrorCode.ShouldBe(400);
        signupEx.RpcError.Message.ShouldBe("PHONE_NUMBER_APP_SIGNUP_FORBIDDEN");
    }

    [RequiresMongoDbFact]
    public async Task Published_flood_and_revoked_apps_are_rejected_and_cache_invalidation_works()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var service = CreateService(mongo.Database);
        await service.EnsureInitializedAndSeededAsync();

        var col = mongo.Database.GetCollection<BsonDocument>(ApiAppConsts.CollectionName);
        await col.InsertOneAsync(new BsonDocument
        {
            ["_id"] = "app-10000002",
            ["ApiId"] = 10000002,
            ["ApiHash"] = "11111111222222223333333344444444",
            ["OwnerUserId"] = 2010002L,
            ["Title"] = "Leaked Sample App",
            ["ShortName"] = "leakedsample",
            ["ShortNameNormalized"] = "leakedsample",
            ["Platform"] = "other",
            ["IsOfficial"] = false,
            ["CanSignUp"] = false,
            ["IsPublishedFlood"] = true,
            ["IsRevoked"] = false,
            ["CreatedAt"] = 1700000000L,
            ["UpdatedAt"] = 1700000000L
        });

        var floodEx = await Should.ThrowAsync<RpcException>(() =>
            service.ValidateAuthAppAsync(10000002, "11111111222222223333333344444444", checkPublishedFlood: true));
        floodEx.RpcError.Message.ShouldBe("API_ID_PUBLISHED_FLOOD");

        // Revoke + invalidate cache -> API_ID_INVALID even when checkPublishedFlood == false
        await col.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("ApiId", 10000002),
            Builders<BsonDocument>.Update.Set("IsRevoked", true));
        service.Invalidate(10000002);

        var revokedEx = await Should.ThrowAsync<RpcException>(() =>
            service.ValidateAuthAppAsync(10000002, "11111111222222223333333344444444", checkPublishedFlood: false));
        revokedEx.RpcError.Message.ShouldBe("API_ID_INVALID");
    }

    private static ApiAppService CreateService(IMongoDatabase db, bool allowUnofficialSignUp = false)
    {
        var opts = new MyTelegramMessengerServerOptions
        {
            ApiApps = new ApiAppsConfig
            {
                StrictValidation = true,
                AllowUnofficialSignUp = allowUnofficialSignUp
            }
        };
        var monitor = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        monitor.Setup(x => x.CurrentValue).Returns(opts);
        return new ApiAppService(db, monitor.Object, NullLogger<ApiAppService>.Instance);
    }
}
