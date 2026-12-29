using System.Reflection;
using System.Security.Cryptography;
using EventFlow;
using EventFlow.Aggregates;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.User;
using MyTelegram.Domain.Extensions;
using MyTelegram.Domain.Sagas;
using MyTelegram.Domain.Sagas.Events;
using MyTelegram.Domain.Sagas.Identities;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.QueryServer.DomainEventHandlers;
using MyTelegram.Messenger.Services.ApiApps;
using MyTelegram.Messenger.Services.Auth;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Email;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Passkey;
using MyTelegram.Messenger.Services.Passport;
using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Impl;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Account;
using MyTelegram.Schema.Auth;
using MyTelegram.Services.Services;
using MyTelegram.Services.TLObjectConverters;

namespace MyTelegram.Messenger.Tests.TwoFactor;

/// <summary>
/// Comprehensive unit tests for Track 1 Deliverable 1:
/// - UserAggregate / UserReadModel HasPassword, SensitiveEnabled, LoginEmail events
/// - TwoFactorService: HasPassword sync + cache invalidation, separated UnconfirmedRecoveryEmail,
///   CSPRNG 6-digit codes, tmp_passwords creation &amp; validation
/// - GetPasswordSettingsHandler security fix (SRP mandatory when 2FA enabled)
/// - UpdatePasswordSettingsHandler (clear recovery email with flag bit 1 + empty email)
/// - GetPasswordHandler (LoginEmailPattern from user.Email, HasRecovery preserved during recovery)
/// - ResetPasswordHandler (PASSWORD_EMPTY guard, push security notification to other sessions)
/// - RecoverPasswordHandler (IEmailSender invoked when newSettings.Email set)
/// - RequestPasswordRecoveryHandler &amp; ResendPasswordEmailHandler (6-digit CSPRNG)
/// - GetTmpPasswordHandler (Period 60..86400, SRP verify, 32-byte TTmpPassword)
/// - 2FA enforcement (SESSION_PASSWORD_NEEDED) on all login flows including backward-compatible check
/// </summary>
public class TwoFactorAndPasswordHandlersTests(MongoFixture fixture) : IClassFixture<MongoFixture>
{
    private const long TestUserId = 2050001;

    [Fact]
    public async Task UserAggregate_And_UserReadModel_Apply_HasPassword_SensitiveEnabled_And_LoginEmail_Events()
    {
        var userId = UserId.Create(TestUserId);
        var aggregate = new UserAggregate(userId);
        aggregate.CreateUser(
            RequestInfo.Empty,
            TestUserId,
            accessHash: 123456L,
            phoneNumber: "12025550100",
            firstName: "Alice",
            lastName: "Smith");

        aggregate.UpdateUserHasPassword(true);
        aggregate.UpdateUserSensitiveEnabled(RequestInfo.Empty, true);
        aggregate.UpdateUserLoginEmail("alice@example.com");

        var events = aggregate.UncommittedEvents.Select(x => x.AggregateEvent).ToList();
        var created = events.OfType<UserCreatedEvent>().Single();
        var hasPw = events.OfType<UserHasPasswordUpdatedEvent>().Single();
        var sensitive = events.OfType<UserSensitiveEnabledUpdatedEvent>().Single();
        var loginEmail = events.OfType<UserLoginEmailUpdatedEvent>().Single();

        hasPw.HasPassword.ShouldBeTrue();
        sensitive.SensitiveEnabled.ShouldBeTrue();
        loginEmail.Email.ShouldBe("alice@example.com");

        var rm = new UserReadModel();
        await rm.ApplyAsync(null!, Wrap(userId, created, 1), CancellationToken.None);
        rm.HasPassword.ShouldBeFalse();
        rm.SensitiveEnabled.ShouldBeFalse();
        rm.Email.ShouldBeNull();

        await rm.ApplyAsync(null!, Wrap(userId, hasPw, 2), CancellationToken.None);
        await rm.ApplyAsync(null!, Wrap(userId, sensitive, 3), CancellationToken.None);
        await rm.ApplyAsync(null!, Wrap(userId, loginEmail, 4), CancellationToken.None);

        rm.HasPassword.ShouldBeTrue();
        rm.SensitiveEnabled.ShouldBeTrue();
        rm.Email.ShouldBe("alice@example.com");

        // Clearing password & login email works too.
        aggregate.UpdateUserHasPassword(false);
        aggregate.UpdateUserLoginEmail(null);
        await rm.ApplyAsync(null!, Wrap(userId, aggregate.UncommittedEvents.Select(x => x.AggregateEvent).OfType<UserHasPasswordUpdatedEvent>().Last(), 5), CancellationToken.None);
        await rm.ApplyAsync(null!, Wrap(userId, aggregate.UncommittedEvents.Select(x => x.AggregateEvent).OfType<UserLoginEmailUpdatedEvent>().Last(), 6), CancellationToken.None);
        rm.HasPassword.ShouldBeFalse();
        rm.Email.ShouldBeNull();
    }

    [RequiresMongoDbFact]
    public async Task TwoFactorService_SyncsUserHasPassword_InvalidatesCache_PreservesConfirmedEmail_And_ManagesTmpPasswords()
    {
        const long uid = 2050010;
        var commandBus = new Mock<ICommandBus>();
        var userAppService = new Mock<IUserAppService>();
        var eventBus = new Mock<IEventBus>();
        var srpCache = new InMemoryCacheManager<SrpSessionCache>();
        var service = new TwoFactorService(fixture.Server!.Database, srpCache, commandBus.Object, userAppService.Object, eventBus.Object);

        // 1. CSPRNG 6-digit numeric code format
        for (var i = 0; i < 20; i++)
        {
            var code = service.GenerateNumericCode();
            code.Length.ShouldBe(6);
            int.TryParse(code, out var numeric).ShouldBeTrue();
            numeric.ShouldBeInRange(100000, 999999);
        }

        // 2. SetPasswordAsync syncs UserAggregate.HasPassword = true and invalidates user cache
        await service.SetPasswordAsync(uid, RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32),
            RandomNumberGenerator.GetBytes(256), "my-hint");

        (await service.HasPasswordAsync(uid)).ShouldBeTrue();
        commandBus.Verify(x => x.PublishAsync(
            It.Is<UpdateUserHasPasswordCommand>(c => c.HasPassword == true && c.AggregateId == UserId.Create(uid)),
            It.IsAny<CancellationToken>()), Times.Once);
        userAppService.Verify(x => x.InvalidateCache(uid), Times.Once);
        eventBus.Verify(x => x.PublishAsync(It.Is<UserCacheInvalidatedEvent>(e => e.UserId == uid), It.IsAny<string?>()), Times.Once);

        // 3. Separate UnconfirmedRecoveryEmail vs confirmed RecoveryEmail:
        //    Confirm email1, then start changing to email2, then cancel -> email1 MUST remain intact!
        await service.SetRecoveryEmailAsync(uid, "confirmed@example.com", "123456");
        (await service.GetRecoveryEmailAsync(uid)).ShouldBeNull();
        (await service.GetUnconfirmedRecoveryEmailAsync(uid)).ShouldBe("confirmed@example.com");

        (await service.ConfirmUnconfirmedEmailAsync(uid, "000000")).ShouldBe(RecoveryCodeCheckResult.CodeInvalid);
        (await service.ConfirmUnconfirmedEmailAsync(uid, "123456")).ShouldBe(RecoveryCodeCheckResult.Ok);
        (await service.GetRecoveryEmailAsync(uid)).ShouldBe("confirmed@example.com");
        (await service.GetUnconfirmedRecoveryEmailAsync(uid)).ShouldBeNull();

        await service.SetRecoveryEmailAsync(uid, "pending@example.com", "654321");
        (await service.GetRecoveryEmailAsync(uid)).ShouldBe("confirmed@example.com");
        (await service.GetUnconfirmedRecoveryEmailAsync(uid)).ShouldBe("pending@example.com");

        await service.CancelRecoveryEmailAsync(uid);
        (await service.GetUnconfirmedRecoveryEmailAsync(uid)).ShouldBeNull();
        (await service.GetRecoveryEmailAsync(uid)).ShouldBe("confirmed@example.com");

        // 4. Requesting password recovery keeps confirmed RecoveryEmail (HasRecovery == true)
        (await service.SetPasswordRecoveryCodeAsync((await service.GetPasswordAsync(uid))!, "789012")).ShouldBeTrue();
        (await service.GetRecoveryEmailAsync(uid)).ShouldBe("confirmed@example.com");
        (await service.RecoverAsync(uid, "999999", null)).ShouldBe(RecoveryCodeCheckResult.CodeInvalid);
        (await service.CheckRecoveryCodeAsync(uid, "789012")).ShouldBe(RecoveryCodeCheckResult.Ok);
        var replacement = new RecoveryPassword(new byte[32], new byte[32], new byte[256], null, null, null);
        var results = await Task.WhenAll(service.RecoverAsync(uid, "789012", replacement),
            service.RecoverAsync(uid, "789012", replacement));
        results.Count(r => r == RecoveryCodeCheckResult.Ok).ShouldBe(1);
        // Single-use: second consume returns ExpiredOrMissing
        (await service.RecoverAsync(uid, "789012", null)).ShouldBe(RecoveryCodeCheckResult.ExpiredOrMissing);

        // 5. Temporary payment password creation, validation, wrong user/bytes rejection, invalidation on password removal
        var (tmpPassword, validUntil) = await service.CreateTmpPasswordAsync(uid, 600);
        tmpPassword.Length.ShouldBe(32);
        validUntil.ShouldBeGreaterThan(DateTime.UtcNow.ToTimestamp() + 500);

        (await service.ValidateTmpPasswordAsync(uid, tmpPassword)).ShouldBeTrue();
        (await service.ValidateTmpPasswordAsync(uid + 1, tmpPassword)).ShouldBeFalse();
        var tampered = (byte[])tmpPassword.Clone();
        tampered[0] ^= 0xff;
        (await service.ValidateTmpPasswordAsync(uid, tampered)).ShouldBeFalse();

        // 6. RemovePasswordAsync syncs HasPassword = false, invalidates cache, and invalidates tmp_passwords
        await service.RemovePasswordAsync(uid);
        (await service.HasPasswordAsync(uid)).ShouldBeFalse();
        (await service.ValidateTmpPasswordAsync(uid, tmpPassword)).ShouldBeFalse();
        commandBus.Verify(x => x.PublishAsync(
            It.Is<UpdateUserHasPasswordCommand>(c => c.HasPassword == false && c.AggregateId == UserId.Create(uid)),
            It.IsAny<CancellationToken>()), Times.Once);
        userAppService.Verify(x => x.InvalidateCache(uid), Times.Exactly(3));
    }

    [Fact]
    public async Task GetPasswordSettingsHandler_RejectsEmptyPassword_When2FaIsEnabled_AndAcceptsValidSrp()
    {
        var twoFactor = new Mock<ITwoFactorService>();
        twoFactor.Setup(x => x.GetPasswordAsync(TestUserId)).ReturnsAsync(new UserPasswordDocument { Id = TestUserId });
        twoFactor.Setup(x => x.GetRecoveryEmailAsync(TestUserId)).ReturnsAsync("secret@example.com");
        twoFactor.Setup(x => x.GetUserIdBySrpIdAsync(1L)).ReturnsAsync(TestUserId);
        twoFactor.Setup(x => x.GetUserIdBySrpIdAsync(99L)).ReturnsAsync(TestUserId);
        twoFactor.Setup(x => x.VerifySrpAsync(TestUserId, 99L, It.IsAny<byte[]>(), It.IsAny<byte[]>()))
            .ReturnsAsync(true);

        var handler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.GetPasswordSettingsHandler",
            twoFactor.Object);

        // SECURITY FIX: TInputCheckPasswordEmpty MUST fail with 400 PASSWORD_HASH_INVALID when 2FA is enabled.
        var ex = await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, CreateInput(TestUserId),
            new RequestGetPasswordSettings { Password = new TInputCheckPasswordEmpty() }));
        ex.RpcError.ErrorCode.ShouldBe(400);
        ex.RpcError.Message.ShouldBe("PASSWORD_HASH_INVALID");

        // Invalid SRP proof fails with 400 PASSWORD_HASH_INVALID
        var exWrongSrp = await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, CreateInput(TestUserId),
            new RequestGetPasswordSettings
            {
                Password = new TInputCheckPasswordSRP { SrpId = 1L, A = new byte[256], M1 = new byte[32] }
            }));
        exWrongSrp.RpcError.Message.ShouldBe("PASSWORD_HASH_INVALID");

        // Valid SRP returns settings including recovery email
        var result = await InvokeAsync(handler, CreateInput(TestUserId),
            new RequestGetPasswordSettings
            {
                Password = new TInputCheckPasswordSRP { SrpId = 99L, A = new byte[256], M1 = new byte[32] }
            });
        var settings = ((TRpcResult)result).Result.ShouldBeOfType<TPasswordSettings>();
        settings.Email.ShouldBe("secret@example.com");
    }

    [Fact]
    public async Task UpdatePasswordSettingsHandler_ClearsRecoveryEmail_WhenFlagBit1SetWithEmptyEmail()
    {
        var twoFactor = new Mock<ITwoFactorService>();
        twoFactor.Setup(x => x.GetPasswordAsync(TestUserId)).ReturnsAsync(new UserPasswordDocument { Id = TestUserId, RecoveryEmail = "old@example.com" });
        twoFactor.Setup(x => x.GetUserIdBySrpIdAsync(55L)).ReturnsAsync(TestUserId);
        twoFactor.Setup(x => x.VerifySrpAsync(TestUserId, 55L, It.IsAny<byte[]>(), It.IsAny<byte[]>())).ReturnsAsync(true);

        var emailSender = new Mock<IEmailSender>();
        var handler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.UpdatePasswordSettingsHandler",
            Mock.Of<MyTelegram.Messenger.Services.Auth.ISessionFreshnessChecker>(),
            twoFactor.Object,
            emailSender.Object,
            new Mock<IPassportValueStore>().Object,
            new Mock<IPassportErrorStore>().Object,
            new Mock<IPassportVerificationStore>().Object);

        var inputSettings = new TPasswordInputSettings
        {
            Flags = 2, // bit 1 set: Email explicitly provided
            Email = string.Empty
        };

        var result = await InvokeAsync(handler, CreateInput(TestUserId), new RequestUpdatePasswordSettings
        {
            Password = new TInputCheckPasswordSRP { SrpId = 55L, A = new byte[256], M1 = new byte[32] },
            NewSettings = inputSettings
        });

        ((TRpcResult)result).Result.ShouldBeOfType<TBoolTrue>();
        twoFactor.Verify(x => x.ClearRecoveryEmailAsync(TestUserId), Times.Once);
        emailSender.Verify(x => x.SendVerificationCodeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task GetPasswordHandler_UsesVerifiedLoginEmail_Not2FaRecoveryEmail_ForLoginEmailPattern()
    {
        var requested = DateTime.UtcNow.AddDays(-2);
        var twoFactor = new Mock<ITwoFactorService>();
        twoFactor.Setup(x => x.GetPasswordAsync(TestUserId)).ReturnsAsync(new UserPasswordDocument
        {
            Id = TestUserId,
            Hint = "hint",
            Salt1 = new byte[32],
            Salt2 = new byte[32],
            G = SrpConstants.G,
            P = SrpConstants.P2048,
            RecoveryEmail = "recovery2fa@example.com",
            IsPasswordResetRequested = true,
            PasswordResetRequestedAt = requested,
            UnconfirmedRecoveryEmail = "pending@example.com"
        });
        twoFactor.Setup(x => x.GetUnconfirmedRecoveryEmailAsync(TestUserId)).ReturnsAsync("pending@example.com");
        twoFactor.Setup(x => x.GenerateSrpParamsAsync(TestUserId)).ReturnsAsync((new byte[256], 42L));
        twoFactor.Setup(x => x.GetRecoveryEmailPattern("recovery2fa@example.com")).Returns("r***a@example.com");
        twoFactor.Setup(x => x.GetRecoveryEmailPattern("pending@example.com")).Returns("p***g@example.com");
        twoFactor.Setup(x => x.GetRecoveryEmailPattern("login@company.org")).Returns("l***n@company.org");

        var userRm = new Mock<IUserReadModel>();
        userRm.SetupGet(x => x.Email).Returns("login@company.org");
        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(x => x.GetAsync((long?)TestUserId)).ReturnsAsync(userRm.Object);

        var passportStore = new Mock<IPassportValueStore>();

        var handler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.GetPasswordHandler",
            twoFactor.Object,
            passportStore.Object,
            userAppService.Object);

        var result = await InvokeAsync(handler, CreateInput(TestUserId), new RequestGetPassword());
        var pw = ((TRpcResult)result).Result.ShouldBeOfType<TPassword>();

        pw.HasPassword.ShouldBeTrue();
        pw.HasRecovery.ShouldBeTrue();
        pw.PendingResetDate.ShouldBe(requested.AddDays(7).ToTimestamp());
        pw.EmailUnconfirmedPattern.ShouldBe("p***g@example.com");
        pw.LoginEmailPattern.ShouldBe("l***n@company.org");
    }

    [RequiresMongoDbFact]
    public async Task RecoveryChallengeExpiresOnChangeAndLimitsConcurrentAttempts()
    {
        const long uid = 2050082;
        var service = new TwoFactorService(fixture.Server!.Database, new InMemoryCacheManager<SrpSessionCache>());
        await service.SetPasswordAsync(uid, new byte[32], new byte[32], new byte[256], null);
        await service.SetRecoveryEmailAsync(uid, "first@example.com", "123456");
        (await service.ConfirmRecoveryEmailAsync(uid, "123456")).ShouldBeTrue();
        var original = (await service.GetPasswordAsync(uid))!;
        (await service.SetPasswordRecoveryCodeAsync(original, "111111")).ShouldBeTrue();
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => service.CheckRecoveryCodeAsync(uid, "222222")));
        (await service.GetPasswordAsync(uid))!.RecoveryEmailCodeFailedCount.ShouldBe(5);
        (await service.RecoverAsync(uid, "111111", null)).ShouldBe(RecoveryCodeCheckResult.ExpiredOrMissing);
        (await service.SetPasswordRecoveryCodeAsync((await service.GetPasswordAsync(uid))!, "333333")).ShouldBeTrue();
        await service.SetRecoveryEmailAsync(uid, "second@example.com", "654321");
        (await service.ConfirmRecoveryEmailAsync(uid, "654321")).ShouldBeTrue();
        (await service.SetPasswordRecoveryCodeAsync(original, "111111")).ShouldBeFalse();
        (await service.CheckRecoveryCodeAsync(uid, "333333")).ShouldBe(RecoveryCodeCheckResult.ExpiredOrMissing);
        (await service.SetPasswordRecoveryCodeAsync((await service.GetPasswordAsync(uid))!, "444444")).ShouldBeTrue();
        await service.SetPasswordAsync(uid, new byte[32], new byte[32], new byte[256], "changed");
        (await service.RecoverAsync(uid, "444444", null)).ShouldBe(RecoveryCodeCheckResult.ExpiredOrMissing);
        (await service.GetPasswordAsync(uid))!.Hint.ShouldBe("changed");
        (await service.SetPasswordRecoveryCodeAsync((await service.GetPasswordAsync(uid))!, "555555")).ShouldBeTrue();
        (await service.RecoverAsync(uid, "555555", null)).ShouldBe(RecoveryCodeCheckResult.Ok);
        (await service.HasPasswordAsync(uid)).ShouldBeFalse();
    }

    [Fact]
    public async Task FailedDeliveryDoesNotActivateRecoveryCode()
    {
        var service = new Mock<ITwoFactorService>();
        var sender = new Mock<IEmailSender>();
        var handler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.RequestPasswordRecoveryHandler",
            service.Object, sender.Object);
        Task<RpcException> Request() => Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(handler, CreateInput(TestUserId), new RequestRequestPasswordRecovery()));
        (await Request()).RpcError.Message.ShouldBe("PASSWORD_EMPTY");
        var doc = new UserPasswordDocument { Id = TestUserId };
        service.Setup(x => x.GetPasswordAsync(TestUserId)).ReturnsAsync(doc);
        (await Request()).RpcError.Message.ShouldBe("PASSWORD_RECOVERY_NA");
        doc.RecoveryEmail = "owner@example.com";
        service.Setup(x => x.GetRecoveryEmailPattern(doc.RecoveryEmail)).Returns("o****@example.com");
        service.Setup(x => x.GenerateNumericCode()).Returns("123456");
        sender.Setup(x => x.SendVerificationCodeAsync(doc.RecoveryEmail, It.IsAny<string>(), "123456", It.IsAny<string?>()))
            .ReturnsAsync(new EmailSendResult(true, false));
        (await Request()).RpcError.Message.ShouldBe("SEND_CODE_UNAVAILABLE");
        service.Verify(x => x.SetPasswordRecoveryCodeAsync(It.IsAny<UserPasswordDocument>(), It.IsAny<string>()), Times.Never);
    }

    [RequiresMongoDbFact]
    public async Task PasswordReset_RequiresSamePendingRequestAndPasswordForSevenDays()
    {
        const long uid = 2050011;
        var database = fixture.Server!.Database;
        var service = new TwoFactorService(database, new InMemoryCacheManager<SrpSessionCache>());
        var passwords = database.GetCollection<UserPasswordDocument>("user-password");
        await service.SetPasswordAsync(uid, new byte[32], new byte[32], new byte[256], null);
        var version = (await service.GetPasswordAsync(uid))!.PasswordUpdatedAt;
        var starts = await Task.WhenAll(service.StartPasswordResetAsync(uid, version),
            service.StartPasswordResetAsync(uid, version));
        var started = starts.Single(t => t.HasValue)!.Value;
        (await service.TryCompletePasswordResetAsync(uid, started)).ShouldBeFalse();
        (await service.DeclinePasswordResetAsync(uid)).ShouldBeTrue();
        (await service.DeclinePasswordResetAsync(uid)).ShouldBeFalse();
        (await service.StartPasswordResetAsync(uid, version)).ShouldBeNull();

        var old = DateTime.UtcNow.AddDays(-8);
        async Task SeedMatureRequest() => await passwords.UpdateOneAsync(p => p.Id == uid,
            Builders<UserPasswordDocument>.Update.Set(p => p.PasswordUpdatedAt, old.AddDays(-1))
                .Set(p => p.PasswordResetRetryAt, null)
                .Set(p => p.IsPasswordResetRequested, true).Set(p => p.PasswordResetRequestedAt, old));

        await SeedMatureRequest();
        await service.SetPasswordAsync(uid, new byte[32], new byte[32], new byte[256], "changed");
        (await service.GetPasswordResetStateAsync(uid)).ShouldBeNull();
        (await service.TryCompletePasswordResetAsync(uid, old)).ShouldBeFalse();
        (await service.HasPasswordAsync(uid)).ShouldBeTrue();

        await SeedMatureRequest();
        (await service.TryCompletePasswordResetAsync(uid, old.AddDays(-1))).ShouldBeFalse();
        var completions = await Task.WhenAll(service.TryCompletePasswordResetAsync(uid, old),
            service.TryCompletePasswordResetAsync(uid, old));
        completions.Count(success => success).ShouldBe(1);
        (await service.HasPasswordAsync(uid)).ShouldBeFalse();
    }

    [Fact]
    public async Task ResetPasswordHandler_Requires2Fa_AndPushesSecurityNotificationToOtherSessions()
    {
        var twoFactor = new Mock<ITwoFactorService>();
        var sender = new Mock<IObjectMessageSender>();
        var handler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.ResetPasswordHandler",
            twoFactor.Object, sender.Object);

        // No 2FA configured -> PASSWORD_EMPTY
        twoFactor.Setup(x => x.GetPasswordAsync(TestUserId)).ReturnsAsync((UserPasswordDocument?)null);
        var ex = await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, CreateInput(TestUserId), new RequestResetPassword()));
        ex.RpcError.Message.ShouldBe("PASSWORD_EMPTY");

        // 2FA configured, fresh reset request -> starts 7-day wait and pushes TUpdateServiceNotification to other sessions
        twoFactor.Setup(x => x.GetPasswordAsync(TestUserId)).ReturnsAsync(new UserPasswordDocument { Id = TestUserId });
        var started = DateTime.UtcNow;
        twoFactor.Setup(x => x.StartPasswordResetAsync(TestUserId, null)).ReturnsAsync(started);

        var result = await InvokeAsync(handler, CreateInput(TestUserId, permAuthKeyId: 777L), new RequestResetPassword());
        var until = ((TRpcResult)result).Result.ShouldBeOfType<TResetPasswordRequestedWait>().UntilDate;
        until.ShouldBe(started.AddDays(7).ToTimestamp());
        twoFactor.Setup(x => x.GetPasswordAsync(TestUserId)).ReturnsAsync(new UserPasswordDocument
        {
            Id = TestUserId, IsPasswordResetRequested = true, PasswordResetRequestedAt = started
        });
        var again = await InvokeAsync(handler, CreateInput(TestUserId), new RequestResetPassword());
        ((TRpcResult)again).Result.ShouldBeOfType<TResetPasswordRequestedWait>().UntilDate.ShouldBe(until);
        twoFactor.Setup(x => x.GetPasswordAsync(TestUserId)).ReturnsAsync(new UserPasswordDocument
        {
            Id = TestUserId, PasswordResetRetryAt = started.AddDays(7)
        });
        var retry = await InvokeAsync(handler, CreateInput(TestUserId), new RequestResetPassword());
        ((TRpcResult)retry).Result.ShouldBeOfType<TResetPasswordFailedWait>().RetryDate.ShouldBe(until);

        twoFactor.Verify(x => x.StartPasswordResetAsync(TestUserId, null), Times.Once);
        sender.Verify(x => x.PushMessageToPeerAsync(
            It.Is<Peer>(p => p.PeerType == PeerType.User && p.PeerId == TestUserId),
            It.Is<TUpdates>(u => u.Updates.OfType<TUpdateServiceNotification>().Any(n => n.Type == "PasswordResetRequested")),
            777L,
            It.IsAny<long?>(),
            It.IsAny<long?>(),
            It.IsAny<long?>(),
            It.IsAny<int>(),
            It.IsAny<int?>(),
            It.IsAny<long>(),
            It.IsAny<PushData?>(),
            It.IsAny<List<long>?>()), Times.Once);
    }

    [Fact]
    public async Task RecoverPasswordHandler_SendsVerificationEmail_WhenNewSettingsIncludeEmail()
    {
        var twoFactor = new Mock<ITwoFactorService>();
        twoFactor.Setup(x => x.GetPasswordAsync(TestUserId)).ReturnsAsync(new UserPasswordDocument { Id = TestUserId });
        twoFactor.Setup(x => x.RecoverAsync(TestUserId, "654321", It.IsAny<RecoveryPassword>())).ReturnsAsync(RecoveryCodeCheckResult.Ok);
        twoFactor.Setup(x => x.GenerateNumericCode()).Returns("112233");

        var emailSender = new Mock<IEmailSender>();
        emailSender.Setup(x => x.SendVerificationCodeAsync("newrecovery@example.com", It.IsAny<string>(), "112233", null))
            .ReturnsAsync(new EmailSendResult(true, true));
        var userRm = new Mock<IUserReadModel>();
        userRm.SetupGet(x => x.UserId).Returns(TestUserId);
        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(x => x.GetAsync(TestUserId)).ReturnsAsync(userRm.Object);
        var authConverter = new Mock<IAuthorizationConverter>();
        authConverter.Setup(x => x.CreateAuthorization(It.IsAny<IUser?>(), It.IsAny<bool>()))
            .Returns(new Schema.Auth.TAuthorization());
        var layered = new Mock<ILayeredService<IAuthorizationConverter>>();
        layered.Setup(x => x.GetConverter(It.IsAny<int>())).Returns(authConverter.Object);

        var userConverter = new Mock<IUserConverterService>();
        userConverter.Setup(x => x.ToUser(
                It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IUserReadModel>(),
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>?>(), It.IsAny<IContactReadModel?>(),
                It.IsAny<IContactReadModel?>(), It.IsAny<IReadOnlyCollection<IPrivacyReadModel>?>()))
            .Returns(new TUser { Id = TestUserId });

        var handler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.RecoverPasswordHandler",
            twoFactor.Object,
            emailSender.Object,
            userAppService.Object,
            layered.Object,
            userConverter.Object,
            new Mock<IPhotoAppService>().Object,
            new Mock<IEventBus>().Object,
            Mock.Of<MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard>());

        var req = new RequestRecoverPassword
        {
            Code = "654321",
            NewSettings = new TPasswordInputSettings
            {
                Flags = 3,
                NewAlgo = new TPasswordKdfAlgoSHA256SHA256PBKDF2HMACSHA512iter100000SHA256ModPow
                {
                    Salt1 = new byte[32],
                    Salt2 = new byte[32],
                    G = SrpConstants.G,
                    P = SrpConstants.P2048
                },
                NewPasswordHash = new byte[256],
                Hint = "new-hint",
                Email = "newrecovery@example.com"
            }
        };

        var res = await InvokeAsync(handler, CreateInput(TestUserId), req);
        ((TRpcResult)res).Result.ShouldBeOfType<Schema.Auth.TAuthorization>();

        twoFactor.Verify(x => x.RecoverAsync(TestUserId, "654321", It.Is<RecoveryPassword>(p =>
            p.Email == "newrecovery@example.com" && p.ConfirmationCode == "112233")), Times.Once);
        emailSender.Verify(x => x.SendVerificationCodeAsync(
            "newrecovery@example.com",
            It.IsAny<string>(),
            "112233",
            It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task RequestPasswordRecovery_And_ResendPasswordEmail_UseCsprng6DigitCodes()
    {
        var twoFactor = new Mock<ITwoFactorService>();
        twoFactor.Setup(x => x.GetPasswordAsync(TestUserId)).ReturnsAsync(new UserPasswordDocument
        {
            Id = TestUserId,
            RecoveryEmail = "confirmed@example.com"
        });
        twoFactor.Setup(x => x.GetUnconfirmedRecoveryEmailAsync(TestUserId)).ReturnsAsync("unconfirmed@example.com");
        twoFactor.Setup(x => x.GenerateNumericCode()).Returns("847291");
        twoFactor.Setup(x => x.GetRecoveryEmailPattern("confirmed@example.com")).Returns("c***d@example.com");
        twoFactor.Setup(x => x.SetPasswordRecoveryCodeAsync(It.IsAny<UserPasswordDocument>(), "847291")).ReturnsAsync(true);

        var emailSender = new Mock<IEmailSender>();
        emailSender.Setup(x => x.SendVerificationCodeAsync("confirmed@example.com", It.IsAny<string>(), "847291", It.IsAny<string?>()))
            .ReturnsAsync(new EmailSendResult(true, true));

        var reqRecHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.RequestPasswordRecoveryHandler",
            twoFactor.Object, emailSender.Object);
        var recResult = await InvokeAsync(reqRecHandler, CreateInput(TestUserId), new RequestRequestPasswordRecovery());
        ((TRpcResult)recResult).Result.ShouldBeOfType<TPasswordRecovery>().EmailPattern.ShouldBe("c***d@example.com");
        twoFactor.Verify(x => x.SetPasswordRecoveryCodeAsync(It.Is<UserPasswordDocument>(p => p.Id == TestUserId), "847291"), Times.Once);
        emailSender.Verify(x => x.SendVerificationCodeAsync("confirmed@example.com", It.IsAny<string>(), "847291", It.IsAny<string?>()), Times.Once);

        var resendHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.ResendPasswordEmailHandler",
            twoFactor.Object, emailSender.Object);
        var resendResult = await InvokeAsync(resendHandler, CreateInput(TestUserId), new RequestResendPasswordEmail());
        ((TRpcResult)resendResult).Result.ShouldBeOfType<TBoolTrue>();
        twoFactor.Verify(x => x.SetRecoveryEmailAsync(TestUserId, "unconfirmed@example.com", "847291"), Times.Once);
        emailSender.Verify(x => x.SendVerificationCodeAsync("unconfirmed@example.com", It.IsAny<string>(), "847291", It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task GetTmpPasswordHandler_ValidatesPeriod_VerifiesSrp_AndReturnsTmpPassword()
    {
        var twoFactor = new Mock<ITwoFactorService>();
        twoFactor.Setup(x => x.GetPasswordAsync(TestUserId)).ReturnsAsync(new UserPasswordDocument { Id = TestUserId });
        twoFactor.Setup(x => x.GetUserIdBySrpIdAsync(12L)).ReturnsAsync(TestUserId);
        twoFactor.Setup(x => x.VerifySrpAsync(TestUserId, 12L, It.IsAny<byte[]>(), It.IsAny<byte[]>())).ReturnsAsync(true);
        var expectedBytes = RandomNumberGenerator.GetBytes(32);
        twoFactor.Setup(x => x.CreateTmpPasswordAsync(TestUserId, 1800)).ReturnsAsync((expectedBytes, 1900001800));

        var handler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.GetTmpPasswordHandler",
            twoFactor.Object);

        // Period < 60 or > 86400 -> PERIOD_INVALID
        var lowEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, CreateInput(TestUserId),
            new RequestGetTmpPassword { Period = 30, Password = new TInputCheckPasswordEmpty() }));
        lowEx.RpcError.Message.ShouldBe("PERIOD_INVALID");

        var highEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, CreateInput(TestUserId),
            new RequestGetTmpPassword { Period = 90000, Password = new TInputCheckPasswordEmpty() }));
        highEx.RpcError.Message.ShouldBe("PERIOD_INVALID");

        // Non-SRP password rejected
        var emptyEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, CreateInput(TestUserId),
            new RequestGetTmpPassword { Period = 600, Password = new TInputCheckPasswordEmpty() }));
        emptyEx.RpcError.Message.ShouldBe("PASSWORD_HASH_INVALID");

        // Valid SRP returns 32-byte TTmpPassword
        var ok = await InvokeAsync(handler, CreateInput(TestUserId), new RequestGetTmpPassword
        {
            Period = 1800,
            Password = new TInputCheckPasswordSRP { SrpId = 12L, A = new byte[256], M1 = new byte[32] }
        });
        var tmp = ((TRpcResult)ok).Result.ShouldBeOfType<TTmpPassword>();
        tmp.TmpPassword.ToArray().ShouldBe(expectedBytes);
        tmp.ValidUntil.ShouldBe(1900001800);
    }

    [Fact]
    public async Task AllLoginFlows_Enforce2Fa_SessionPasswordNeeded_IncludingBackwardCompatibleFallback()
    {
        // UserReadModel has legacy HasPassword == false, while TwoFactorService reports true -> MUST still enforce 2FA!
        var legacyUser = new Mock<IUserReadModel>();
        legacyUser.SetupGet(x => x.UserId).Returns(TestUserId);
        legacyUser.SetupGet(x => x.HasPassword).Returns(false);
        legacyUser.SetupGet(x => x.IsDeleted).Returns((bool?)null);

        var twoFactor = new Mock<ITwoFactorService>();
        twoFactor.Setup(x => x.HasPasswordAsync(TestUserId)).ReturnsAsync(true);

        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(x => x.GetAsync(TestUserId)).ReturnsAsync(legacyUser.Object);

        // 1. OtherDomainEventHandler (SignInSuccessSagaEvent)
        var objSender = new Mock<IObjectMessageSender>();
        var eventBus = new Mock<IEventBus>();
        var otherHandler = new OtherDomainEventHandler(
            objSender.Object,
            new Mock<ICommandBus>().Object,
            new Mock<IIdGenerator>().Object,
            new Mock<IAckCacheService>().Object,
            eventBus.Object,
            new Mock<IQueryProcessor>().Object,
            userAppService.Object,
            new Mock<IUpdatesConverterService>().Object,
            new Mock<IUserConverterService>().Object,
            new Mock<ILayeredService<IAuthorizationConverter>>().Object,
            new Mock<ILayeredService<IPeerNotifySettingsConverter>>().Object,
            new Mock<ICacheManager<GlobalPrivacySettingsCacheItem>>().Object,
            twoFactor.Object,
            Mock.Of<MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard>(),
            NullLogger<OtherDomainEventHandler>.Instance);

        var signInEvent = new SignInSuccessSagaEvent(
            RequestInfo.Empty with { ReqMsgId = 10L, AuthKeyId = 111L, PermAuthKeyId = 222L },
            tempAuthKeyId: 111L,
            permAuthKeyId: 222L,
            userId: TestUserId,
            accessHash: 999L,
            signUpRequired: false,
            phoneNumber: "12025550100",
            firstName: "Alice",
            lastName: null,
            hasPassword: false); // stale read model flag!
        var signInDomainEvent = new DomainEvent<SignInSaga, SignInSagaId, SignInSuccessSagaEvent>(
            signInEvent, Metadata.Empty, DateTimeOffset.UtcNow, new SignInSagaId("signin-test-1"), 1);

        await otherHandler.HandleAsync(signInDomainEvent, CancellationToken.None);

        objSender.Verify(x => x.SendRpcMessageToClientAsync(
            It.Is<RequestInfo>(r => r.ReqMsgId == 10L),
            It.Is<TRpcError>(e => e.ErrorCode == 401 && e.ErrorMessage == "SESSION_PASSWORD_NEEDED"),
            It.IsAny<int>()), Times.Once);
        eventBus.Verify(x => x.PublishAsync(
            It.Is<UserSignInSuccessEvent>(e => e.UserId == TestUserId && e.PasswordState == PasswordState.WaitingForVerify),
            It.IsAny<string?>()), Times.Once);

        // 2. SendCodeHandler (LogoutTokens path throws SESSION_PASSWORD_NEEDED instead of returning null!)
        var tokenBytes = RandomNumberGenerator.GetBytes(20);
        var hashHelper = new Mock<IHashHelper>();
        var futureAuthCache = new Mock<ICacheManager<FutureAuthTokenCacheItem>>();
        futureAuthCache.Setup(x => x.GetManyAsync(It.IsAny<IReadOnlyList<string>>()))
            .ReturnsAsync((IReadOnlyList<string> keys) =>
                (IDictionary<string, FutureAuthTokenCacheItem>)keys.ToDictionary(
                    k => k,
                    _ => new FutureAuthTokenCacheItem(TestUserId, "12025550100")));
        var qp = new Mock<IQueryProcessor>();
        qp.Setup(x => x.ProcessAsync(It.IsAny<GetUserByPhoneNumberQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(legacyUser.Object);
        var sendCodeOpts = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        sendCodeOpts.SetupGet(x => x.CurrentValue).Returns(new MyTelegramMessengerServerOptions
        {
            CheckPhoneNumberFormat = false,
            VerificationCodeExpirationSeconds = 300
        });
        var sendCodeEventBus = new Mock<IEventBus>();

        var sendCodeHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.SendCodeHandler",
            new Mock<ICommandBus>().Object,
            new Mock<IPeerHelper>().Object,
            sendCodeOpts.Object,
            qp.Object,
            futureAuthCache.Object,
            hashHelper.Object,
            new Mock<ICountryHelper>().Object,
            new Mock<ICacheHelper<long, long>>().Object,
            new Mock<IScheduleAppService>().Object,
            new Mock<ILayeredService<IAuthorizationConverter>>().Object,
            new Mock<IUserConverterService>().Object,
            new Mock<IVerificationCodeGenerator>().Object,
            sendCodeEventBus.Object,
            new Mock<IApiAppService>().Object,
            Mock.Of<MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard>(),
            twoFactor.Object);

        var sendCodeEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(sendCodeHandler, CreateInput(),
            new RequestSendCode
            {
                PhoneNumber = "12025550100",
                ApiId = 1,
                ApiHash = "hash",
                Settings = new TCodeSettings { LogoutTokens = new TVector<ReadOnlyMemory<byte>> { tokenBytes } }
            }));
        sendCodeEx.RpcError.ErrorCode.ShouldBe(401);
        sendCodeEx.RpcError.Message.ShouldBe("SESSION_PASSWORD_NEEDED");

        // 3. ImportLoginTokenHandler enforces SESSION_PASSWORD_NEEDED
        var rawToken = RandomNumberGenerator.GetBytes(32);
        var loginTokenStore = new Mock<ILoginTokenStore>();
        loginTokenStore.Setup(x => x.ConsumeByTokenAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LoginTokenCacheItem(100L, TestUserId, rawToken, DateTime.UtcNow.ToTimestamp() + 60, 1));
        var importQrHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.ImportLoginTokenHandler",
            loginTokenStore.Object,
            twoFactor.Object,
            new Mock<IEventBus>().Object,
            userAppService.Object,
            new Mock<ILayeredService<IAuthorizationConverter>>().Object,
            new Mock<IUserConverterService>().Object,
            new Mock<IPhotoAppService>().Object,
            Mock.Of<MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard>(),
            null);

        var qrEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(importQrHandler, CreateInput(),
            new RequestImportLoginToken { Token = rawToken }));
        qrEx.RpcError.ErrorCode.ShouldBe(401);
        qrEx.RpcError.Message.ShouldBe("SESSION_PASSWORD_NEEDED");

        // 4. ImportWebTokenAuthorizationHandler enforces SESSION_PASSWORD_NEEDED
        var webStore = new Mock<IWebTokenAuthStore>();
        webStore.Setup(x => x.ConsumeAsync("web-tok", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebTokenAuthRecord(TestUserId, 1, DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds()));
        var importWebHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.ImportWebTokenAuthorizationHandler",
            webStore.Object,
            twoFactor.Object,
            new Mock<IEventBus>().Object,
            userAppService.Object,
            new Mock<ILayeredService<IAuthorizationConverter>>().Object,
            new Mock<IUserConverterService>().Object,
            new Mock<IPhotoAppService>().Object,
            new Mock<IApiAppService>().Object,
            Mock.Of<MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard>());

        var webEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(importWebHandler, CreateInput(),
            new RequestImportWebTokenAuthorization { ApiId = 1, ApiHash = "hash", WebAuthToken = "web-tok" }));
        webEx.RpcError.ErrorCode.ShouldBe(401);
        webEx.RpcError.Message.ShouldBe("SESSION_PASSWORD_NEEDED");

        // 5. FinishPasskeyLoginHandler enforces SESSION_PASSWORD_NEEDED
        var passkeyService = new Mock<IPasskeyService>();
        passkeyService.Setup(x => x.VerifyLoginAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(),
                It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<string>()))
            .ReturnsAsync(new PasskeyLoginResult(new PasskeyDocument { Id = "cred-1", UserId = TestUserId }, 1, 1, TestUserId));
        var passkeyHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.FinishPasskeyLoginHandler",
            passkeyService.Object,
            twoFactor.Object,
            userAppService.Object,
            new Mock<ILayeredService<IAuthorizationConverter>>().Object,
            new Mock<IUserConverterService>().Object,
            new Mock<IPhotoAppService>().Object,
            new Mock<IEventBus>().Object,
            NullLogger<MyTelegram.Messenger.Handlers.LatestLayer.Auth.FinishPasskeyLoginHandler>.Instance,
            Mock.Of<MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard>());

        var passkeyEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(passkeyHandler, CreateInput(),
            new RequestFinishPasskeyLogin
            {
                Credential = new TInputPasskeyCredentialPublicKey
                {
                    Id = "cred-1",
                    RawId = "cred-1",
                    Response = new TInputPasskeyResponseLogin
                    {
                        ClientData = new TDataJSON { Data = "{}" },
                        AuthenticatorData = new byte[37],
                        Signature = new byte[64],
                        UserHandle = "1:2050001"
                    }
                }
            }));
        passkeyEx.RpcError.ErrorCode.ShouldBe(401);
        passkeyEx.RpcError.Message.ShouldBe("SESSION_PASSWORD_NEEDED");
    }

    private static IDomainEvent<UserAggregate, UserId, TEvent> Wrap<TEvent>(UserId id, TEvent e, int seq)
        where TEvent : IAggregateEvent<UserAggregate, UserId> =>
        new DomainEvent<UserAggregate, UserId, TEvent>(e, Metadata.Empty, DateTimeOffset.UtcNow, id, seq);

    private static RequestInput CreateInput(long userId = 0, long permAuthKeyId = 200L) => new(
        ConnectionId: "conn-1",
        ConnectionType: default,
        RequestId: Guid.NewGuid(),
        ObjectId: 0u,
        ReqMsgId: 1L,
        SeqNumber: 0,
        UserId: userId,
        AuthKeyId: 100L,
        PermAuthKeyId: permAuthKeyId,
        Layer: 237,
        Date: 1700000000L,
        DeviceType: default,
        ClientIp: "127.0.0.1",
        SessionId: 1L,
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
