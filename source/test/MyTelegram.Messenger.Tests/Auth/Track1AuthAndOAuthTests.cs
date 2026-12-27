using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EventFlow;
using EventFlow.Aggregates;
using EventFlow.Queries;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.AppCode;
using MyTelegram.Domain.Aggregates.Device;
using MyTelegram.Domain.Aggregates.User;
using MyTelegram.Domain.Extensions;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.AccountDeletion;
using MyTelegram.Messenger.Services.ApiApps;
using MyTelegram.Messenger.Services.Auth;
using MyTelegram.Messenger.Services.Email;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Passkey;
using MyTelegram.Messenger.Services.Passport;
using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Messenger.Tests.TwoFactor;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Impl;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Account;
using MyTelegram.Schema.Auth;
using MyTelegram.Schema.Extensions;
using MyTelegram.Services.Services;
using MyTelegram.Services.TLObjectConverters;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Tests.Auth;

/// <summary>
/// Comprehensive unit tests for Track 1 Deliverable 2:
/// - OAuthIdTokenVerifier (Google RS256, Apple ES256, JWKS caching/rotation, negative security checks)
/// - SignInHandler (EmailVerification Code/Google/Apple, IsDeleted filter)
/// - SendVerifyEmailCodeHandler &amp; VerifyEmailHandler (CSPRNG, scoping, OAuth, AppCode creation)
/// - AppCodeReadModel subscriptions, ResendCodeHandler (SEND_CODE_UNAVAILABLE/Canceled),
///   ResetLoginEmailHandler (TASK_ALREADY_EXISTS), SignUpHandler (NoJoinedNotifications)
/// - ExportAuthorizationHandler &amp; ImportAuthorizationHandler (single-use replay fix, DcId validation)
/// - BindTempAuthKeyHandler (real MTProto 1.0 AES-256-IGE decryption + ExpiresAt + DeviceReadModel)
/// - ExportLoginTokenHandler &amp; ImportLoginTokenHandler (multi-DC migrateTo, TTL expiry)
/// - ReportMissingCodeHandler (missing_code_reports)
/// - Ed25519Verifier (RFC 8032 test vectors), PasskeyAaguidRegistry, InitPasskeyRegistrationHandler
///   (PASSKEYS_TOO_MUCH), AccountDeletionService (passkey deletion)
/// </summary>
public class Track1AuthAndOAuthTests(MongoFixture fixture) : IClassFixture<MongoFixture>
{
    [Fact]
    public async Task CheckPasswordHandler_AllowsVerifiedSrpLogin_WhenTransportUserContextIsStale()
    {
        const long oldSessionUserId = 1474613640;
        const long destinationUserId = 1474613641;
        const long srpId = 987654321;

        var redisDb = new Mock<IDatabase>();
        redisDb.Setup(x => x.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(),
                It.IsAny<RedisValue[]>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(RedisResult.Create((RedisValue)0));
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(x => x.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(redisDb.Object);

        var twoFactor = new Mock<ITwoFactorService>();
        twoFactor.Setup(x => x.GetUserIdBySrpIdAsync(srpId)).ReturnsAsync(destinationUserId);
        twoFactor.Setup(x => x.VerifySrpAsync(destinationUserId, srpId, It.IsAny<byte[]>(), It.IsAny<byte[]>()))
            .ReturnsAsync(true);

        var userReadModel = new Mock<IUserReadModel>();
        userReadModel.SetupGet(x => x.UserId).Returns(destinationUserId);
        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(x => x.GetAsync(destinationUserId)).ReturnsAsync(userReadModel.Object);

        var guard = new Mock<IAuthKeyBindingGuard>();
        var eventBus = new Mock<IEventBus>();
        eventBus.Setup(x => x.PublishAsync(It.IsAny<BindUserIdToSessionEvent>(), It.IsAny<string?>()))
            .Returns(Task.CompletedTask);
        eventBus.Setup(x => x.PublishAsync(It.IsAny<UserSignInSuccessEvent>(), It.IsAny<string?>()))
            .Returns(Task.CompletedTask);

        var authorization = new Mock<MyTelegram.Schema.Auth.IAuthorization>();
        var authConverter = new Mock<IAuthorizationConverter>();
        authConverter.Setup(x => x.CreateAuthorization(It.IsAny<IUser>(), false)).Returns(authorization.Object);
        var layered = new Mock<ILayeredService<IAuthorizationConverter>>();
        layered.Setup(x => x.GetConverter(It.IsAny<int>())).Returns(authConverter.Object);

        var userConverter = new Mock<IUserConverterService>();
        userConverter.Setup(x => x.ToUser(It.IsAny<IRequestWithAccessHashKeyId>(), userReadModel.Object,
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>?>(), It.IsAny<IContactReadModel?>(),
                It.IsAny<IContactReadModel?>(), It.IsAny<IReadOnlyCollection<IPrivacyReadModel>?>()))
            .Returns(new TUser());
        var photos = new Mock<IPhotoAppService>();
        photos.Setup(x => x.GetPhotosAsync(userReadModel.Object, It.IsAny<IContactReadModel?>()))
            .ReturnsAsync(Array.Empty<IPhotoReadModel>());

        var handler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.CheckPasswordHandler",
            redis.Object, twoFactor.Object, userAppService.Object, layered.Object, userConverter.Object,
            photos.Object, eventBus.Object, guard.Object);
        var result = await InvokeAsync(handler, CreateInput(oldSessionUserId), new RequestCheckPassword
        {
            Password = new TInputCheckPasswordSRP { SrpId = srpId, A = new byte[256], M1 = new byte[32] }
        });

        ((TRpcResult)result).Result.ShouldBe(authorization.Object);
        guard.Verify(x => x.ClaimVerifiedOwnershipAsync(200L, destinationUserId, It.IsAny<CancellationToken>()), Times.Once);
        twoFactor.Verify(x => x.VerifySrpAsync(destinationUserId, srpId, It.IsAny<byte[]>(), It.IsAny<byte[]>()), Times.Once);
    }

    [Fact]
    public async Task OAuthIdTokenVerifier_VerifiesValidGoogleRs256_AndRejectsInvalidTokens()
    {
        using var rsa = RSA.Create(2048);
        var jwksJson = BuildRsaJwks("google-k1", rsa);

        var httpHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(jwksJson, Encoding.UTF8, "application/json")
        });

        var options = new StaticOptionsMonitor<OAuthOptions>(new OAuthOptions
        {
            GoogleClientIds = ["test-google-client-id.apps.googleusercontent.com"],
            JwksCacheMinutes = 60
        });

        using var jwksProvider = new HttpJwksProvider(options, httpHandler);
        var verifier = new OAuthIdTokenVerifier(options, jwksProvider, NullLogger<OAuthIdTokenVerifier>.Instance);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // 1. Valid Google token
        var validJwt = SignRsaJwt(rsa, "google-k1", "RS256", new Dictionary<string, object>
        {
            ["iss"] = "https://accounts.google.com",
            ["aud"] = "test-google-client-id.apps.googleusercontent.com",
            ["sub"] = "1082938471234",
            ["email"] = "Alice@Gmail.com",
            ["email_verified"] = true,
            ["iat"] = now - 10,
            ["exp"] = now + 3600
        });
        var verified = await verifier.VerifyGoogleIdTokenAsync(validJwt);
        verified.ShouldNotBeNull();
        verified.Provider.ShouldBe("google");
        verified.Subject.ShouldBe("1082938471234");
        verified.Email.ShouldBe("alice@gmail.com");
        verified.EmailVerified.ShouldBeTrue();

        // 2. Expired token -> rejected
        var expiredJwt = SignRsaJwt(rsa, "google-k1", "RS256", new Dictionary<string, object>
        {
            ["iss"] = "https://accounts.google.com",
            ["aud"] = "test-google-client-id.apps.googleusercontent.com",
            ["sub"] = "1082938471234",
            ["email"] = "alice@gmail.com",
            ["email_verified"] = true,
            ["exp"] = now - 600
        });
        (await verifier.VerifyGoogleIdTokenAsync(expiredJwt)).ShouldBeNull();

        // 3. Wrong audience -> rejected
        var wrongAudJwt = SignRsaJwt(rsa, "google-k1", "RS256", new Dictionary<string, object>
        {
            ["iss"] = "https://accounts.google.com",
            ["aud"] = "other-client.apps.googleusercontent.com",
            ["sub"] = "1082938471234",
            ["email"] = "alice@gmail.com",
            ["email_verified"] = true,
            ["exp"] = now + 3600
        });
        (await verifier.VerifyGoogleIdTokenAsync(wrongAudJwt)).ShouldBeNull();

        // 4. Wrong issuer -> rejected
        var wrongIssJwt = SignRsaJwt(rsa, "google-k1", "RS256", new Dictionary<string, object>
        {
            ["iss"] = "https://evil.example.com",
            ["aud"] = "test-google-client-id.apps.googleusercontent.com",
            ["sub"] = "1082938471234",
            ["email"] = "alice@gmail.com",
            ["email_verified"] = true,
            ["exp"] = now + 3600
        });
        (await verifier.VerifyGoogleIdTokenAsync(wrongIssJwt)).ShouldBeNull();

        // 5. email_verified = false -> rejected
        var unverifiedEmailJwt = SignRsaJwt(rsa, "google-k1", "RS256", new Dictionary<string, object>
        {
            ["iss"] = "https://accounts.google.com",
            ["aud"] = "test-google-client-id.apps.googleusercontent.com",
            ["sub"] = "1082938471234",
            ["email"] = "alice@gmail.com",
            ["email_verified"] = false,
            ["exp"] = now + 3600
        });
        (await verifier.VerifyGoogleIdTokenAsync(unverifiedEmailJwt)).ShouldBeNull();

        // 6. Tampered signature -> rejected
        var parts = validJwt.Split('.');
        var sigBytes = Base64UrlDecode(parts[2]);
        sigBytes[0] ^= 0xff;
        var tamperedJwt = $"{parts[0]}.{parts[1]}.{Base64UrlEncode(sigBytes)}";
        (await verifier.VerifyGoogleIdTokenAsync(tamperedJwt)).ShouldBeNull();

        // 7. alg=none attack -> rejected
        var algNoneHeader = Base64UrlEncode(Encoding.UTF8.GetBytes("{\"alg\":\"none\",\"typ\":\"JWT\"}"));
        var algNoneJwt = $"{algNoneHeader}.{parts[1]}.";
        (await verifier.VerifyGoogleIdTokenAsync(algNoneJwt)).ShouldBeNull();
    }

    [Fact]
    public async Task OAuthIdTokenVerifier_VerifiesAppleEs256_AndRefreshesJwksOnKeyRotation()
    {
        using var ec1 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var ec2 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var jwks1 = BuildEcJwks("apple-old", ec1);
        var jwks2 = BuildEcJwks("apple-new", ec2);

        var fetchCount = 0;
        var httpHandler = new StubHttpMessageHandler(_ =>
        {
            var n = Interlocked.Increment(ref fetchCount);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(n == 1 ? jwks1 : jwks2, Encoding.UTF8, "application/json")
            };
        });

        var options = new StaticOptionsMonitor<OAuthOptions>(new OAuthOptions
        {
            AppleClientIds = ["com.example.testgram"],
            JwksCacheMinutes = 60
        });

        using var jwksProvider = new HttpJwksProvider(options, httpHandler);
        var verifier = new OAuthIdTokenVerifier(options, jwksProvider, NullLogger<OAuthIdTokenVerifier>.Instance);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // First call caches jwks1
        var jwt1 = SignEcJwt(ec1, "apple-old", new Dictionary<string, object>
        {
            ["iss"] = "https://appleid.apple.com",
            ["aud"] = "com.example.testgram",
            ["sub"] = "000123.abcdef.0123",
            ["email"] = "bob@icloud.com",
            ["email_verified"] = "true", // Apple frequently sends string "true"
            ["exp"] = now + 3600
        });
        var id1 = await verifier.VerifyAppleIdTokenAsync(jwt1);
        id1.ShouldNotBeNull();
        id1.Provider.ShouldBe("apple");
        id1.Email.ShouldBe("bob@icloud.com");
        fetchCount.ShouldBe(1);

        // Second call with rotated kid triggers forceRefresh and verifies with jwks2
        var jwt2 = SignEcJwt(ec2, "apple-new", new Dictionary<string, object>
        {
            ["iss"] = "https://appleid.apple.com",
            ["aud"] = "com.example.testgram",
            ["sub"] = "000456.ghijkl.0456",
            ["email"] = "carol@icloud.com",
            ["email_verified"] = true,
            ["exp"] = now + 3600
        });
        var id2 = await verifier.VerifyAppleIdTokenAsync(jwt2);
        id2.ShouldNotBeNull();
        id2.Email.ShouldBe("carol@icloud.com");
        fetchCount.ShouldBe(2);
    }

    [Fact]
    public async Task SignInHandler_HandlesEmailVerificationGoogle_AndFiltersDeletedUsers()
    {
        var commandBus = new Mock<ICommandBus>();
        var qp = new Mock<IQueryProcessor>();
        var redisDb = new Mock<IDatabase>();
        redisDb.Setup(x => x.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(),
            It.IsAny<RedisValue[]>(), It.IsAny<CommandFlags>())).ReturnsAsync(RedisResult.Create((RedisValue)0));
        redisDb.Setup(x => x.StringIncrementAsync(It.IsAny<RedisKey>(), It.IsAny<long>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(1L);
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(x => x.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(redisDb.Object);

        var userRm = new Mock<IUserReadModel>();
        userRm.SetupGet(x => x.UserId).Returns(2060001L);
        userRm.SetupGet(x => x.IsDeleted).Returns((bool?)null);
        userRm.SetupGet(x => x.Email).Returns("alice@gmail.com");

        qp.Setup(x => x.ProcessAsync(It.IsAny<GetUserByPhoneNumberQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(userRm.Object);
        var activeAppCode = new Mock<IAppCodeReadModel>();
        activeAppCode.SetupGet(x => x.Code).Returns("77777");
        activeAppCode.SetupGet(x => x.Expire).Returns(DateTime.UtcNow.ToTimestamp() + 300);
        activeAppCode.SetupGet(x => x.Canceled).Returns(false);
        activeAppCode.SetupGet(x => x.Email).Returns("alice@gmail.com");
        qp.Setup(x => x.ProcessAsync(It.IsAny<GetLatestAppCodeQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(activeAppCode.Object);

        var oauthVerifier = new Mock<IOAuthIdTokenVerifier>();
        oauthVerifier.Setup(x => x.VerifyGoogleIdTokenAsync("valid-google-jwt", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OAuthVerifiedIdentity("google", "sub-1", "alice@gmail.com", true));
        oauthVerifier.Setup(x => x.VerifyGoogleIdTokenAsync("wrong-email-jwt", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OAuthVerifiedIdentity("google", "sub-2", "mallory@gmail.com", true));
        oauthVerifier.Setup(x => x.VerifyGoogleIdTokenAsync("bad-jwt", It.IsAny<CancellationToken>()))
            .ReturnsAsync((OAuthVerifiedIdentity?)null);

        var bindingGuard = new Mock<MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard>();
        bindingGuard.Setup(x => x.EnsurePhoneLoginAsync(200L, 0L, It.IsAny<CancellationToken>()))
            .Callback(() => RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError());
        var handler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.SignInHandler",
            commandBus.Object,
            NullLogger<MyTelegram.Messenger.Handlers.LatestLayer.Auth.SignInHandler>.Instance,
            qp.Object,
            redis.Object,
            bindingGuard.Object,
            oauthVerifier.Object);

        // Invalid Google token -> 400 CODE_INVALID
        var badEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, CreateInput(), new RequestSignIn
        {
            PhoneNumber = "12025550111",
            PhoneCodeHash = "hash1",
            EmailVerification = new TEmailVerificationGoogle { Token = "bad-jwt" }
        }));
        badEx.RpcError.Message.ShouldBe("CODE_INVALID");

        // Mismatched OAuth email -> 400 EMAIL_NOT_ALLOWED
        var wrongEmailEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, CreateInput(), new RequestSignIn
        {
            PhoneNumber = "12025550111",
            PhoneCodeHash = "hash1",
            EmailVerification = new TEmailVerificationGoogle { Token = "wrong-email-jwt" }
        }));
        wrongEmailEx.RpcError.Message.ShouldBe("EMAIL_NOT_ALLOWED");

        // Valid Google token matching user's email -> publishes CheckSignInCodeCommand with appCode.Code
        await InvokeAsync(handler, CreateInput(), new RequestSignIn
        {
            PhoneNumber = "12025550111",
            PhoneCodeHash = "hash1",
            EmailVerification = new TEmailVerificationGoogle { Token = "valid-google-jwt" }
        });
        commandBus.Verify(x => x.PublishAsync(
            It.Is<CheckSignInCodeCommand>(c => c.UserId == 2060001L && c.Code == "77777"),
            It.IsAny<CancellationToken>()), Times.Once);

        // Deleted user is filtered out (UserId == 0 passed to CheckSignInCodeCommand)
        var deletedUser = new Mock<IUserReadModel>();
        deletedUser.SetupGet(x => x.UserId).Returns(2060002L);
        deletedUser.SetupGet(x => x.IsDeleted).Returns(true);
        qp.Setup(x => x.ProcessAsync(It.IsAny<GetUserByPhoneNumberQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(deletedUser.Object);

        var deletedSignIn = await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, CreateInput(), new RequestSignIn
        {
            PhoneNumber = "12025550112",
            PhoneCodeHash = "hash2",
            PhoneCode = "12345"
        }));
        deletedSignIn.RpcError.Message.ShouldBe("AUTH_KEY_UNREGISTERED");
        commandBus.Verify(x => x.PublishAsync(
            It.Is<CheckSignInCodeCommand>(c => c.UserId == 0L),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [RequiresMongoDbFact]
    public async Task SendVerifyEmailCode_And_VerifyEmail_WorkEndToEnd_ForLoginSetupAndLoginChange()
    {
        const long uid = 2060010L;
        var emailSender = new Mock<IEmailSender>();
        string? capturedCode = null;
        emailSender
            .Setup(x => x.SendVerificationCodeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()))
            .Callback<string, string, string, string?>((_, _, c, _) => capturedCode = c)
            .ReturnsAsync(new EmailSendResult(true, true));

        var userWithEmail = new Mock<IUserReadModel>();
        userWithEmail.SetupGet(x => x.UserId).Returns(uid);
        userWithEmail.SetupGet(x => x.Email).Returns("existing@example.com");
        var userWithoutEmail = new Mock<IUserReadModel>();
        userWithoutEmail.SetupGet(x => x.UserId).Returns(uid + 1);
        userWithoutEmail.SetupGet(x => x.Email).Returns((string?)null);

        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(x => x.GetAsync(uid)).ReturnsAsync(userWithEmail.Object);
        userAppService.Setup(x => x.GetAsync(uid + 1)).ReturnsAsync(userWithoutEmail.Object);

        var sendHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.SendVerifyEmailCodeHandler",
            fixture.Server!.Database, emailSender.Object, userAppService.Object);

        // LoginChange without an existing login email -> 400 EMAIL_NOT_SETUP
        var noSetupEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(sendHandler, CreateInput(uid + 1),
            new RequestSendVerifyEmailCode
            {
                Email = "new@example.com",
                Purpose = new TEmailVerifyPurposeLoginChange()
            }));
        noSetupEx.RpcError.Message.ShouldBe("EMAIL_NOT_SETUP");

        // LoginSetup sends a CSPRNG 6-digit code
        var sentRes = await InvokeAsync(sendHandler, CreateInput(0), new RequestSendVerifyEmailCode
        {
            Email = "setup@example.com",
            Purpose = new TEmailVerifyPurposeLoginSetup { PhoneNumber = "12025550199", PhoneCodeHash = "ph1" }
        });
        ((TRpcResult)sentRes).Result.ShouldBeOfType<TSentEmailCode>().Length.ShouldBe(6);
        capturedCode.ShouldNotBeNull();
        capturedCode!.Length.ShouldBe(6);
        int.TryParse(capturedCode, out var num).ShouldBeTrue();
        num.ShouldBeInRange(100000, 999999);

        // VerifyEmail for LoginSetup creates real AppCodeAggregate via CreateAppCodeCommand
        var commandBus = new Mock<ICommandBus>();
        var qp = new Mock<IQueryProcessor>();
        var codeGen = new Mock<IVerificationCodeGenerator>();
        codeGen.Setup(x => x.Generate()).Returns("54321");
        var opts = new StaticOptionsMonitor<MyTelegramMessengerServerOptions>(new MyTelegramMessengerServerOptions
        {
            VerificationCodeExpirationSeconds = 300
        });
        var oauth = new Mock<IOAuthIdTokenVerifier>();
        oauth.Setup(x => x.VerifyGoogleIdTokenAsync("google-ok", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OAuthVerifiedIdentity("google", "g-sub", "newlogin@gmail.com", true));

        var verifyHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.VerifyEmailHandler",
            fixture.Server.Database,
            new Mock<IPassportVerificationStore>().Object,
            oauth.Object,
            commandBus.Object,
            qp.Object,
            userAppService.Object,
            new Mock<IEventBus>().Object,
            codeGen.Object,
            opts);

        var setupVerified = await InvokeAsync(verifyHandler, CreateInput(0), new RequestVerifyEmail
        {
            Purpose = new TEmailVerifyPurposeLoginSetup { PhoneNumber = "12025550199", PhoneCodeHash = "ph1" },
            Verification = new TEmailVerificationCode { Code = capturedCode }
        });
        var verifiedLogin = ((TRpcResult)setupVerified).Result.ShouldBeOfType<TEmailVerifiedLogin>();
        verifiedLogin.Email.ShouldBe("setup@example.com");
        verifiedLogin.SentCode.ShouldBeOfType<TSentCode>();
        commandBus.Verify(x => x.PublishAsync(
            It.Is<CreateAppCodeCommand>(c => c.PhoneNumber == "12025550199" && c.Code == "54321"),
            It.IsAny<CancellationToken>()), Times.Once);

        // VerifyEmail for LoginChange via Google OAuth updates UserAggregate login email
        var changeVerified = await InvokeAsync(verifyHandler, CreateInput(uid), new RequestVerifyEmail
        {
            Purpose = new TEmailVerifyPurposeLoginChange(),
            Verification = new TEmailVerificationGoogle { Token = "google-ok" }
        });
        ((TRpcResult)changeVerified).Result.ShouldBeOfType<TEmailVerified>().Email.ShouldBe("newlogin@gmail.com");
        commandBus.Verify(x => x.PublishAsync(
            It.Is<UpdateUserLoginEmailCommand>(c => c.Email == "newlogin@gmail.com" && c.AggregateId == UserId.Create(uid)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AppCodeReadModel_ResendCode_ResetLoginEmail_And_SignUpNoJoinedNotifications_BehaveCorrectly()
    {
        var now = DateTime.UtcNow.ToTimestamp();
        var id = AppCodeId.Create("12025550155", "hash-xyz");
        var agg = new AppCodeAggregate(id);
        agg.CreateAppCode(RequestInfo.Empty, 42L, "12025550155", "11111", "hash-xyz", now, "a@b.com", AppCodeType.SignInEmailCode);
        agg.ResendCode(RequestInfo.Empty, "22222", AppCodeType.SignInSmsCode, now + 5);
        agg.ResetLoginEmail(RequestInfo.Empty, "33333", now + 10);

        // Second ResetLoginEmail on aggregate raises TASK_ALREADY_EXISTS
        var dupReset = Should.Throw<RpcException>(() => agg.ResetLoginEmail(RequestInfo.Empty, "44444", now + 15));
        dupReset.RpcError.Message.ShouldBe("TASK_ALREADY_EXISTS");

        agg.CancelCode(RequestInfo.Empty, "12025550155", "hash-xyz");

        // Project all four events into AppCodeReadModel
        var events = agg.UncommittedEvents.Select(e => e.AggregateEvent).ToList();
        var rm = new AppCodeReadModel();
        await rm.ApplyAsync(null!, WrapAppCode(id, events.OfType<AppCodeCreatedEvent>().Single(), 1), CancellationToken.None);
        rm.AppCodeType.ShouldBe(AppCodeType.SignInEmailCode);
        rm.TotalSentCount.ShouldBe(1);
        rm.Canceled.ShouldBeFalse();

        await rm.ApplyAsync(null!, WrapAppCode(id, events.OfType<AppCodeResendEvent>().Single(), 2), CancellationToken.None);
        rm.Code.ShouldBe("22222");
        rm.AppCodeType.ShouldBe(AppCodeType.SignInSmsCode);
        rm.TotalSentCount.ShouldBe(2);

        await rm.ApplyAsync(null!, WrapAppCode(id, events.OfType<AppCodeLoginEmailResetEvent>().Single(), 3), CancellationToken.None);
        rm.LoginEmailResetRequested.ShouldBeTrue();
        rm.Code.ShouldBe("33333");

        await rm.ApplyAsync(null!, WrapAppCode(id, events.OfType<AppCodeCanceledEvent>().Single(), 4), CancellationToken.None);
        rm.Canceled.ShouldBeTrue();

        // ResendCodeHandler enforces SEND_CODE_UNAVAILABLE when TotalSentCount >= 2
        var exhaustedCode = new Mock<IAppCodeReadModel>();
        exhaustedCode.SetupGet(x => x.Expire).Returns(now + 300);
        exhaustedCode.SetupGet(x => x.Canceled).Returns(false);
        exhaustedCode.SetupGet(x => x.TotalSentCount).Returns(2);
        exhaustedCode.SetupGet(x => x.AppCodeType).Returns(AppCodeType.SignInSmsCode);

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(x => x.ProcessAsync(It.IsAny<GetLatestAppCodeQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(exhaustedCode.Object);
        var opts = new StaticOptionsMonitor<MyTelegramMessengerServerOptions>(new MyTelegramMessengerServerOptions
        {
            CheckPhoneNumberFormat = false,
            VerificationCodeExpirationSeconds = 300
        });
        var resendHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.ResendCodeHandler",
            qp.Object, new Mock<ICommandBus>().Object, new Mock<IVerificationCodeGenerator>().Object, opts, new Mock<ICountryHelper>().Object);
        var unavailEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(resendHandler, CreateInput(),
            new RequestResendCode { PhoneNumber = "12025550155", PhoneCodeHash = "hash-xyz" }));
        unavailEx.RpcError.ErrorCode.ShouldBe(406);
        unavailEx.RpcError.Message.ShouldBe("SEND_CODE_UNAVAILABLE");

        // ResetLoginEmailHandler enforces TASK_ALREADY_EXISTS when LoginEmailResetRequested == true
        var alreadyResetCode = new Mock<IAppCodeReadModel>();
        alreadyResetCode.SetupGet(x => x.Email).Returns("a@b.com");
        alreadyResetCode.SetupGet(x => x.LoginEmailResetRequested).Returns(true);
        alreadyResetCode.SetupGet(x => x.Expire).Returns(now + 300);
        qp.Setup(x => x.ProcessAsync(It.IsAny<GetLatestAppCodeQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(alreadyResetCode.Object);
        var resetEmailHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.ResetLoginEmailHandler",
            qp.Object, new Mock<ICommandBus>().Object, new Mock<IVerificationCodeGenerator>().Object, opts, new Mock<ICountryHelper>().Object);
        var taskEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(resetEmailHandler, CreateInput(),
            new RequestResetLoginEmail { PhoneNumber = "12025550155", PhoneCodeHash = "hash-xyz" }));
        taskEx.RpcError.Message.ShouldBe("TASK_ALREADY_EXISTS");

        // SignUpHandler forwards NoJoinedNotifications = true onto CheckSignUpCodeCommand
        var signUpBus = new Mock<ICommandBus>();
        var signUpQp = new Mock<IQueryProcessor>();
        signUpQp.Setup(x => x.ProcessAsync(It.IsAny<GetUserByPhoneNumberQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IUserReadModel?)null);
        var signUpGuard = new Mock<IAuthKeyBindingGuard>(MockBehavior.Strict);
        signUpGuard.Setup(g => g.EnsureAlternativeLoginAsync(200, 0, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var signUpHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.SignUpHandler",
            signUpBus.Object, new Mock<IRandomHelper>().Object, signUpQp.Object, Mock.Of<IRegistrationCooldown>(),
            signUpGuard.Object);
        await InvokeAsync(signUpHandler, CreateInput(userId: 42), new RequestSignUp
        {
            PhoneNumber = "12025550177",
            PhoneCodeHash = "h-signup",
            FirstName = "Bob",
            LastName = "Builder",
            NoJoinedNotifications = true
        });
        signUpGuard.VerifyAll();
        signUpBus.Verify(x => x.PublishAsync(
            It.Is<CheckSignUpCodeCommand>(c => c.NoJoinedNotifications && c.FirstName == "Bob" &&
                c.RequestInfo.UserId == 0 && c.RequestInfo.PermAuthKeyId == 200),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExportAndImportAuthorization_AreSingleUse_AndVerifyDcId()
    {
        var cache = new InMemoryCacheManager<AuthorizationCacheItem>();
        var hashHelper = new HashHelper();
        var serverOpts = new MyTelegramMessengerServerOptions
        {
            ThisDcId = 2,
            DcOptions =
            [
                new DcOption { Id = 1, IpAddress = "127.0.0.1", Port = 8001 },
                new DcOption { Id = 2, Enabled = true, IpAddress = "127.0.0.1", Port = 8002 }
            ]
        };

        var exportHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.ExportAuthorizationHandler",
            Microsoft.Extensions.Options.Options.Create(serverOpts),
            new Mock<IRandomHelper>().Object,
            hashHelper,
            NullLogger<MyTelegram.Messenger.Handlers.LatestLayer.Auth.ExportAuthorizationHandler>.Instance,
            cache, Mock.Of<IAuthKeyBindingGuard>());

        var disabled = await Should.ThrowAsync<RpcException>(() => InvokeAsync(exportHandler, CreateInput(userId: 2060020L),
            new RequestExportAuthorization { DcId = 1 }));
        disabled.RpcError.Message.ShouldBe("DC_ID_INVALID");

        var exportedObj = await InvokeAsync(exportHandler, CreateInput(userId: 2060020L),
            new RequestExportAuthorization { DcId = 2 });
        var exported = ((TRpcResult)exportedObj).Result.ShouldBeOfType<TExportedAuthorization>();
        exported.Id.ShouldBe(2060020L);
        exported.Bytes.Length.ShouldBeGreaterThan(0);

        var authConverter = new Mock<IAuthorizationConverter>();
        authConverter.Setup(x => x.CreateAuthorization(It.IsAny<IUser?>(), It.IsAny<bool>()))
            .Returns(new Schema.Auth.TAuthorization());
        var layered = new Mock<ILayeredService<IAuthorizationConverter>>();
        layered.Setup(x => x.GetConverter(It.IsAny<int>())).Returns(authConverter.Object);

        var importedUserRm = new Mock<IUserReadModel>();
        importedUserRm.SetupGet(x => x.UserId).Returns(2060020L);
        var importUserApp = new Mock<IUserAppService>();
        importUserApp.Setup(x => x.GetAsync(2060020L)).ReturnsAsync(importedUserRm.Object);

        var importUserConverter = new Mock<IUserConverterService>();
        importUserConverter.Setup(x => x.ToUser(
                It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IUserReadModel>(),
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>?>(), It.IsAny<IContactReadModel?>(),
                It.IsAny<IContactReadModel?>(), It.IsAny<IReadOnlyCollection<IPrivacyReadModel>?>()))
            .Returns(new TUser { Id = 2060020L });

        // Wrong target DC (ThisDcId = 1, exported for DC 2) -> AUTH_BYTES_INVALID
        var wrongDcHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.ImportAuthorizationHandler",
            hashHelper, cache, new Mock<IEventBus>().Object, importUserApp.Object,
            layered.Object, importUserConverter.Object, new Mock<IPhotoAppService>().Object,
            NullLogger<MyTelegram.Messenger.Handlers.LatestLayer.Auth.ImportAuthorizationHandler>.Instance,
            Mock.Of<MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard>(),
            new StaticOptionsMonitor<MyTelegramMessengerServerOptions>(new MyTelegramMessengerServerOptions { ThisDcId = 1 }),
            null);

        var dcEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(wrongDcHandler, CreateInput(),
            new RequestImportAuthorization { Id = exported.Id, Bytes = exported.Bytes }));
        dcEx.RpcError.Message.ShouldBe("AUTH_BYTES_INVALID");

        // Correct DC (ThisDcId = 2) -> succeeds ONCE
        var importHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.ImportAuthorizationHandler",
            hashHelper, cache, new Mock<IEventBus>().Object, importUserApp.Object,
            layered.Object, importUserConverter.Object, new Mock<IPhotoAppService>().Object,
            NullLogger<MyTelegram.Messenger.Handlers.LatestLayer.Auth.ImportAuthorizationHandler>.Instance,
            Mock.Of<MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard>(),
            new StaticOptionsMonitor<MyTelegramMessengerServerOptions>(serverOpts),
            null);

        var imported = await InvokeAsync(importHandler, CreateInput(),
            new RequestImportAuthorization { Id = exported.Id, Bytes = exported.Bytes });
        ((TRpcResult)imported).Result.ShouldBeOfType<Schema.Auth.TAuthorization>();

        // Replay of the exact same exported bytes MUST fail with AUTH_BYTES_INVALID (fixes RemoveAsync bug!)
        var replayEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(importHandler, CreateInput(),
            new RequestImportAuthorization { Id = exported.Id, Bytes = exported.Bytes }));
        replayEx.RpcError.Message.ShouldBe("AUTH_BYTES_INVALID");
    }

    [RequiresMongoDbFact]
    public async Task BindTempAuthKeyHandler_DecryptsMtProto1EncryptedMessage_AndDeviceReadModelSubscribesToBinding()
    {
        const long permKeyId = 9876543210L;
        const long tempKeyId = 1234567890L;
        const long sessionId = 55555L;
        const long nonce = 777777L;
        var expiresAt = DateTime.UtcNow.ToTimestamp() + 3600;
        var permAuthKeyBytes = RandomNumberGenerator.GetBytes(256);

        // Store perm auth key in eventflow-authkeyreadmodel
        var authKeys = fixture.Server!.Database.GetCollection<BsonDocument>("eventflow-authkeyreadmodel");
        await authKeys.DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("AuthKeyId", permKeyId));
        await authKeys.InsertOneAsync(new BsonDocument
        {
            ["_id"] = $"authkey-{permKeyId}",
            ["AuthKeyId"] = permKeyId,
            ["UserId"] = 0L, ["IsActive"] = true,
            ["Data"] = new BsonBinaryData(permAuthKeyBytes)
        });

        // Build real MTProto 1.0 encrypted binding payload
        var inner = new TBindAuthKeyInner
        {
            Nonce = nonce,
            TempAuthKeyId = tempKeyId,
            PermAuthKeyId = permKeyId,
            TempSessionId = sessionId,
            ExpiresAt = expiresAt
        };
        var innerBytes = inner.ToBytes();
        var unpaddedLen = 32 + innerBytes.Length;
        var paddedLen = unpaddedLen % 16 == 0 ? unpaddedLen : unpaddedLen + (16 - unpaddedLen % 16);
        var plaintext = new byte[paddedLen];
        RandomNumberGenerator.Fill(plaintext.AsSpan(0, 24)); // salt + session_id + msg_id
        BinaryPrimitives.WriteInt32LittleEndian(plaintext.AsSpan(24, 4), 0); // seq_no
        BinaryPrimitives.WriteInt32LittleEndian(plaintext.AsSpan(28, 4), innerBytes.Length);
        innerBytes.CopyTo(plaintext, 32);
        RandomNumberGenerator.Fill(plaintext.AsSpan(unpaddedLen));

        var msgKey = SHA1.HashData(plaintext.AsSpan(0, unpaddedLen))[4..20];
        var aesKey = new byte[32];
        var aesIv = new byte[32];
        MyTelegram.Messenger.Handlers.LatestLayer.Auth.BindTempAuthKeyHandler.DeriveMtProto1AesKeyAndIv(
            permAuthKeyBytes, msgKey, aesKey, aesIv);

        var aesHelper = new AesHelper();
        var ciphertext = new byte[plaintext.Length];
        aesHelper.EncryptIge(plaintext, aesKey, aesIv, ciphertext);

        var encryptedMsg = new byte[24 + ciphertext.Length];
        BinaryPrimitives.WriteInt64LittleEndian(encryptedMsg.AsSpan(0, 8), permKeyId);
        msgKey.CopyTo(encryptedMsg, 8);
        ciphertext.CopyTo(encryptedMsg, 24);

        var deviceMock = new Mock<IDeviceReadModel>();
        deviceMock.SetupGet(x => x.PermAuthKeyId).Returns(permKeyId);
        var qp = new Mock<IQueryProcessor>();
        qp.Setup(x => x.ProcessAsync(It.IsAny<GetDeviceByAuthKeyIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(deviceMock.Object);
        var commandBus = new Mock<ICommandBus>();

        var handler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.BindTempAuthKeyHandler",
            commandBus.Object, qp.Object, new AuthKeyBindingGuard(fixture.Server.Database), fixture.Server.Database, aesHelper);

        var input = CreateInput(userId: 0, authKeyId: tempKeyId, sessionId: sessionId);
        await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, input, new RequestBindTempAuthKey
        {
            PermAuthKeyId = permKeyId, Nonce = nonce, ExpiresAt = expiresAt, EncryptedMessage = innerBytes
        }));
        var result = await InvokeAsync(handler, input, new RequestBindTempAuthKey
        {
            PermAuthKeyId = permKeyId,
            Nonce = nonce,
            ExpiresAt = expiresAt,
            EncryptedMessage = encryptedMsg
        });
        ((TRpcResult)result).Result.ShouldBeOfType<TBoolTrue>();
        commandBus.Verify(x => x.PublishAsync(
            It.Is<BindTempAuthKeyCommand>(c => c.PermAuthKeyId == permKeyId && c.TempAuthKeyId == tempKeyId && c.ExpiresAt == expiresAt),
            It.IsAny<CancellationToken>()), Times.Once);

        // A quarantined key is refused with the error that makes clients generate a new permanent key
        var owners = fixture.Server.Database.GetCollection<BsonDocument>("authkey-owner-registry");
        await owners.InsertOneAsync(new BsonDocument { ["PermAuthKeyId"] = permKeyId, ["State"] = "Quarantined" });
        var refused = await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, input, new RequestBindTempAuthKey
        {
            PermAuthKeyId = permKeyId, Nonce = nonce, ExpiresAt = expiresAt, EncryptedMessage = encryptedMsg
        }));
        refused.RpcError.ShouldBe(RpcErrors.RpcErrors400.EncryptedMessageInvalid);
        commandBus.Verify(x => x.PublishAsync(It.IsAny<BindTempAuthKeyCommand>(), It.IsAny<CancellationToken>()), Times.Once);
        await owners.DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("PermAuthKeyId", permKeyId));

        // DeviceReadModel subscribes to DeviceTempAuthKeyBoundEvent
        var deviceRm = new DeviceReadModel();
        var devId = DeviceId.Create(permKeyId);
        var boundEvt = new DeviceTempAuthKeyBoundEvent(permKeyId, tempKeyId, expiresAt);
        await deviceRm.ApplyAsync(null!, new DomainEvent<DeviceAggregate, DeviceId, DeviceTempAuthKeyBoundEvent>(
            boundEvt, Metadata.Empty, DateTimeOffset.UtcNow, devId, 2), CancellationToken.None);
        deviceRm.TempAuthKeyId.ShouldBe(tempKeyId);
        deviceRm.TempAuthKeyExpiresAt.ShouldBe(expiresAt);
    }

    [Fact]
    public async Task ExportAndImportLoginToken_HandleMultiDcMigrateTo_AndExpiredTtl()
    {
        var tokenBytes = RandomNumberGenerator.GetBytes(32);
        var now = DateTime.UtcNow.ToTimestamp();

        // 1. ExportLoginTokenHandler returns TLoginTokenMigrateTo when accepted token belongs to DC 2 while ThisDcId == 1
        var store = new Mock<ILoginTokenStore>();
        store.Setup(x => x.ConsumeByAuthKeyIdAsync(200L, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LoginTokenCacheItem(200L, 2060030L, tokenBytes, now + 60, DcId: 2));

        var exportHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.ExportLoginTokenHandler",
            store.Object,
            new Mock<ITwoFactorService>().Object,
            new Mock<ICommandBus>().Object,
            new Mock<IRandomHelper>().Object,
            new Mock<IEventBus>().Object,
            new Mock<IUserAppService>().Object,
            new Mock<ILayeredService<IAuthorizationConverter>>().Object,
            new Mock<IUserConverterService>().Object,
            new Mock<IPhotoAppService>().Object,
            new Mock<IApiAppService>().Object,
            Mock.Of<MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard>(),
            new StaticOptionsMonitor<MyTelegramMessengerServerOptions>(new MyTelegramMessengerServerOptions { ThisDcId = 1 }));

        var res = await InvokeAsync(exportHandler, CreateInput(authKeyId: 100L),
            new RequestExportLoginToken { ApiId = 1, ApiHash = "h", ExceptIds = [] });
        var migrate = ((TRpcResult)res).Result.ShouldBeOfType<TLoginTokenMigrateTo>();
        migrate.DcId.ShouldBe(2);
        migrate.Token.ToArray().ShouldBe(tokenBytes);

        // 2. ImportLoginTokenHandler rejects expired token with AUTH_TOKEN_EXPIRED
        var expiredStore = new Mock<ILoginTokenStore>();
        expiredStore.Setup(x => x.ConsumeByTokenAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LoginTokenCacheItem(100L, 2060030L, tokenBytes, now - 10, DcId: 2));
        var importHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.ImportLoginTokenHandler",
            expiredStore.Object,
            new Mock<ITwoFactorService>().Object,
            new Mock<IEventBus>().Object,
            new Mock<IUserAppService>().Object,
            new Mock<ILayeredService<IAuthorizationConverter>>().Object,
            new Mock<IUserConverterService>().Object,
            new Mock<IPhotoAppService>().Object,
            Mock.Of<MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard>(),
            new StaticOptionsMonitor<MyTelegramMessengerServerOptions>(new MyTelegramMessengerServerOptions { ThisDcId = 2 }));

        var expEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(importHandler, CreateInput(),
            new RequestImportLoginToken { Token = tokenBytes }));
        expEx.RpcError.Message.ShouldBe("AUTH_TOKEN_EXPIRED");
    }

    [RequiresMongoDbFact]
    public async Task ReportMissingCodeHandler_ValidatesInput_AndPersistsReport()
    {
        var handler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.ReportMissingCodeHandler",
            fixture.Server!.Database,
            NullLogger<MyTelegram.Messenger.Handlers.LatestLayer.Auth.ReportMissingCodeHandler>.Instance);

        var badPhone = await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, CreateInput(),
            new RequestReportMissingCode { PhoneNumber = "not-a-phone", PhoneCodeHash = "h1", Mnc = "310" }));
        badPhone.RpcError.Message.ShouldBe("PHONE_NUMBER_INVALID");

        var ok = await InvokeAsync(handler, CreateInput(),
            new RequestReportMissingCode { PhoneNumber = "+12025550188", PhoneCodeHash = "hash-miss-1", Mnc = "310" });
        ((TRpcResult)ok).Result.ShouldBeOfType<TBoolTrue>();

        var doc = await fixture.Server.Database.GetCollection<BsonDocument>("missing_code_reports")
            .Find(Builders<BsonDocument>.Filter.Eq("PhoneCodeHash", "hash-miss-1"))
            .FirstOrDefaultAsync();
        doc.ShouldNotBeNull();
        doc["PhoneNumber"].AsString.ShouldBe("12025550188");
        doc["Mnc"].AsString.ShouldBe("310");
    }

    [Fact]
    public void Ed25519Verifier_MatchesOfficialRfc8032Section71TestVectors()
    {
        // RFC 8032 Section 7.1 TEST 1 (empty message)
        var pk1 = Convert.FromHexString("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a");
        var sig1 = Convert.FromHexString(
            "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e06522490155" +
            "5fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b");
        Ed25519Verifier.Verify(pk1, ReadOnlySpan<byte>.Empty, sig1).ShouldBeTrue();
        Ed25519Verifier.Verify(pk1, new byte[] { 0x01 }, sig1).ShouldBeFalse();

        // RFC 8032 Section 7.1 TEST 2 (1-byte message 0x72)
        var pk2 = Convert.FromHexString("3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c");
        var msg2 = Convert.FromHexString("72");
        var sig2 = Convert.FromHexString(
            "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da" +
            "085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00");
        Ed25519Verifier.Verify(pk2, msg2, sig2).ShouldBeTrue();

        // RFC 8032 Section 7.1 TEST 3 (2-byte message 0xaf82)
        var pk3 = Convert.FromHexString("fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025");
        var msg3 = Convert.FromHexString("af82");
        var sig3 = Convert.FromHexString(
            "6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac" +
            "18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a");
        Ed25519Verifier.Verify(pk3, msg3, sig3).ShouldBeTrue();

        // Tampered signature byte must fail
        var badSig3 = (byte[])sig3.Clone();
        badSig3[63] ^= 0x01;
        Ed25519Verifier.Verify(pk3, msg3, badSig3).ShouldBeFalse();
    }

    [Fact]
    public async Task PasskeyAaguidRegistry_InitPasskeyLimit_And_AccountDeletionPasskeyCleanup()
    {
        // 1. AAGUID lookup
        var iCloudBytes = GuidToBigEndianBytes(Guid.Parse("fbfc3007-154e-4ecc-8c0b-6e020557d7bd"));
        PasskeyAaguidRegistry.Resolve(iCloudBytes).Name.ShouldBe("iCloud Keychain");

        var onePassBytes = GuidToBigEndianBytes(Guid.Parse("bada5566-a7aa-401f-bd96-45619a55120d"));
        PasskeyAaguidRegistry.Resolve(onePassBytes).Name.ShouldBe("1Password");

        PasskeyAaguidRegistry.Resolve(new byte[16]).Name.ShouldBe("Passkey");

        // 2. InitPasskeyRegistrationHandler maps PasskeyLimitExceededException -> 400 PASSKEYS_TOO_MUCH
        var passkeyService = new Mock<IPasskeyService>();
        passkeyService.Setup(x => x.CreateRegistrationOptionsAsync(2060040L, It.IsAny<string>()))
            .ThrowsAsync(new PasskeyLimitExceededException());
        var initHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.InitPasskeyRegistrationHandler",
            passkeyService.Object, new Mock<IUserAppService>().Object);

        var limitEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(initHandler, CreateInput(2060040L),
            new RequestInitPasskeyRegistration()));
        limitEx.RpcError.ErrorCode.ShouldBe(400);
        limitEx.RpcError.Message.ShouldBe("PASSKEYS_TOO_MUCH");
    }

    [RequiresMongoDbFact]
    public async Task AccountDeletionService_DeletesAllUserPasskeys()
    {
        const long uid = 2060050L;
        var passkeyService = new Mock<IPasskeyService>();
        var userRm = new Mock<IUserReadModel>();
        userRm.SetupGet(x => x.UserId).Returns(uid);
        userRm.SetupGet(x => x.IsDeleted).Returns((bool?)null);
        userRm.SetupGet(x => x.PhoneNumber).Returns("12025550190");
        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(x => x.GetAsync((long?)uid)).ReturnsAsync(userRm.Object);

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(x => x.ProcessAsync(It.IsAny<GetDeviceByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IDeviceReadModel>());

        var deletionService = new AccountDeletionService(
            fixture.Server!.Database,
            new Mock<ICommandBus>().Object,
            qp.Object,
            new Mock<IEventBus>().Object,
            new Mock<ITwoFactorService>().Object,
            new Mock<IPassportValueStore>().Object,
            new Mock<IPassportErrorStore>().Object,
            new Mock<IPassportVerificationStore>().Object,
            userAppService.Object,
            new StaticOptionsMonitor<MyTelegramMessengerServerOptions>(new MyTelegramMessengerServerOptions()),
            NullLogger<AccountDeletionService>.Instance,
            Mock.Of<IRegistrationCooldown>(),
            passkeyService.Object);

        await deletionService.DeleteAccountAsync(uid, "test");
        passkeyService.Verify(x => x.DeleteAllForUserAsync(uid, It.IsAny<CancellationToken>()), Times.Once);
    }

    private static IDomainEvent<AppCodeAggregate, AppCodeId, TEvent> WrapAppCode<TEvent>(AppCodeId id, TEvent e, int seq)
        where TEvent : IAggregateEvent<AppCodeAggregate, AppCodeId> =>
        new DomainEvent<AppCodeAggregate, AppCodeId, TEvent>(e, Metadata.Empty, DateTimeOffset.UtcNow, id, seq);

    private static byte[] GuidToBigEndianBytes(Guid guid)
    {
        var bytes = guid.ToByteArray();
        // Convert .NET mixed-endian GUID to RFC 4122 big-endian bytes
        Array.Reverse(bytes, 0, 4);
        Array.Reverse(bytes, 4, 2);
        Array.Reverse(bytes, 6, 2);
        return bytes;
    }

    private static string BuildRsaJwks(string kid, RSA rsa)
    {
        var p = rsa.ExportParameters(false);
        return JsonSerializer.Serialize(new
        {
            keys = new[]
            {
                new
                {
                    kty = "RSA",
                    kid,
                    alg = "RS256",
                    use = "sig",
                    n = Base64UrlEncode(p.Modulus!),
                    e = Base64UrlEncode(p.Exponent!)
                }
            }
        });
    }

    private static string BuildEcJwks(string kid, ECDsa ecdsa)
    {
        var p = ecdsa.ExportParameters(false);
        return JsonSerializer.Serialize(new
        {
            keys = new[]
            {
                new
                {
                    kty = "EC",
                    crv = "P-256",
                    kid,
                    alg = "ES256",
                    use = "sig",
                    x = Base64UrlEncode(p.Q.X!),
                    y = Base64UrlEncode(p.Q.Y!)
                }
            }
        });
    }

    private static string SignRsaJwt(RSA rsa, string kid, string alg, Dictionary<string, object> payload)
    {
        var header = Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { alg, kid, typ = "JWT" })));
        var body = Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)));
        var signingInput = Encoding.ASCII.GetBytes($"{header}.{body}");
        var sig = rsa.SignData(signingInput, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{header}.{body}.{Base64UrlEncode(sig)}";
    }

    private static string SignEcJwt(ECDsa ecdsa, string kid, Dictionary<string, object> payload)
    {
        var header = Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { alg = "ES256", kid, typ = "JWT" })));
        var body = Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)));
        var signingInput = Encoding.ASCII.GetBytes($"{header}.{body}");
        var sig = ecdsa.SignData(signingInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{header}.{body}.{Base64UrlEncode(sig)}";
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string s)
    {
        var padded = s.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
        return Convert.FromBase64String(padded);
    }

    private static RequestInput CreateInput(long userId = 0, long authKeyId = 100L, long sessionId = 1L) => new(
        ConnectionId: "conn-1",
        ConnectionType: default,
        RequestId: Guid.NewGuid(),
        ObjectId: 0u,
        ReqMsgId: 1L,
        SeqNumber: 0,
        UserId: userId,
        AuthKeyId: authKeyId,
        PermAuthKeyId: 200L,
        Layer: 237,
        Date: 1700000000L,
        DeviceType: default,
        ClientIp: "127.0.0.1",
        SessionId: sessionId,
        AccessHashKeyId: 300L);

    private static object CreateMessengerHandler(string fullTypeName, params object?[] args)
    {
        var type = typeof(MyTelegramMessengerServerOptions).Assembly.GetType(fullTypeName, throwOnError: true)!;
        return Activator.CreateInstance(type, args)!;
    }

    private static async Task<IObject> InvokeAsync(object handler, IRequestInput input, IObject request)
    {
        var method = handler.GetType().GetMethod("HandleAsync", [typeof(IRequestInput), typeof(IObject)])!;
        var task = (Task<IObject>)method.Invoke(handler, [input, request])!;
        return await task;
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class InMemoryCacheManager<T> : ICacheManager<T> where T : class
    {
        private readonly Dictionary<string, T> _items = new();
        public Task<T?> GetAsync(string key) => Task.FromResult(_items.TryGetValue(key, out var v) ? v : null);
        public Task<IDictionary<string, T>> GetManyAsync(IReadOnlyList<string> keys) =>
            Task.FromResult<IDictionary<string, T>>(keys.Where(_items.ContainsKey).ToDictionary(k => k, k => _items[k]));
        public Task RemoveAsync(string key) { _items.Remove(key); return Task.CompletedTask; }
        public Task SetAsync(string key, T value, int ttlInSeconds = -1) { _items[key] = value; return Task.CompletedTask; }
    }
}
