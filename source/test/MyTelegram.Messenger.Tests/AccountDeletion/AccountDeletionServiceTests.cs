using EventFlow;
using EventFlow.Queries;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Domain.Aggregates.User;
using MyTelegram.Domain.Aggregates.Device;
using MyTelegram.Domain.Aggregates.UserName;
using MyTelegram.Core;
using MyTelegram.Messenger.Services.Passport;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Services.AccountDeletion;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;

namespace MyTelegram.Messenger.Tests.AccountDeletion;

/// <summary>
/// Feature: account deletion — what deleting an account actually does, and the bookkeeping of a
/// deletion that was delayed by a week.
///
/// <para>
/// Deleting wipes the profile, frees every username, revokes every session and drops the 2FA
/// password; messages the user sent to other chats stay where they are, exactly like on the official
/// server. A deletion requested without the 2FA password is parked for a week under a hash that the
/// <c>confirmphone</c> link carries, and only one sweeper pass may execute it.
/// See https://corefork.telegram.org/api/account-deletion
/// </para>
/// </summary>
public class AccountDeletionServiceTests
{
    private const long UserId = 2010001;
    private const long OtherPermAuthKeyId = 555;

    [RequiresMongoDbFact]
    public async Task Deleting_an_account_wipes_the_profile_frees_usernames_and_revokes_every_session()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var eventBus = new Mock<IEventBus>(MockBehavior.Loose);
        var twoFactorService = new Mock<ITwoFactorService>(MockBehavior.Loose);
        var service = CreateService(mongo.Database, commandBus, eventBus, twoFactorService);

        await service.DeleteAccountAsync(UserId, "no longer needed");

        commandBus.Verify(p => p.PublishAsync(
            It.Is<DeleteAccountCommand>(c => c.Reason == "no longer needed"),
            It.IsAny<CancellationToken>()), Times.Once);

        // Both the legacy username and the fragment one go back into circulation.
        commandBus.Verify(p => p.PublishAsync(
            It.Is<DeleteUserNameCommand>(c => c.AggregateId == UserNameId.Create("glebxdlol")),
            It.IsAny<CancellationToken>()), Times.Once);
        commandBus.Verify(p => p.PublishAsync(
            It.Is<DeleteUserNameCommand>(c => c.AggregateId == UserNameId.Create("blockchain")),
            It.IsAny<CancellationToken>()), Times.Once);

        commandBus.Verify(p => p.PublishAsync(
            It.Is<UnRegisterDeviceForAuthKeyCommand>(c => c.PermAuthKeyId == OtherPermAuthKeyId),
            It.IsAny<CancellationToken>()), Times.Once);

        // No session survives, so nothing is spared the revocation.
        eventBus.Verify(p => p.PublishAsync(
            It.Is<SessionRevokedEvent>(e => e.PermAuthKeyId == 0 &&
                                            e.UserId == UserId &&
                                            e.RevokedPermAuthKeyIdList.Contains(OtherPermAuthKeyId)),
            It.IsAny<string?>()), Times.Once);

        twoFactorService.Verify(p => p.RemovePasswordAsync(UserId), Times.Once);
    }

    [RequiresMongoDbFact]
    public async Task A_session_bound_without_a_device_is_logged_out_too()
    {
        // A bot logged in with auth.importBotAuthorization has an auth key bound to it but usually
        // no device: deleting the bot must still end that session.
        using var mongo = EmbeddedMongoServer.Start();
        var authKeys = mongo.Database.GetCollection<BsonDocument>("eventflow-authkeyreadmodel");
        await authKeys.InsertManyAsync([
            new BsonDocument { ["_id"] = "authkey-1", ["AuthKeyId"] = 777L, ["UserId"] = UserId, ["IsActive"] = true },
            new BsonDocument { ["_id"] = "authkey-2", ["AuthKeyId"] = OtherPermAuthKeyId, ["UserId"] = UserId, ["IsActive"] = true },
            new BsonDocument { ["_id"] = "authkey-3", ["AuthKeyId"] = 888L, ["UserId"] = UserId, ["IsActive"] = false },
            new BsonDocument { ["_id"] = "authkey-4", ["AuthKeyId"] = 999L, ["UserId"] = 42L, ["IsActive"] = true }
        ]);
        var eventBus = new Mock<IEventBus>(MockBehavior.Loose);
        var service = CreateService(mongo.Database, eventBus: eventBus);

        await service.RevokeAllSessionsAsync(UserId);

        eventBus.Verify(p => p.PublishAsync(
            It.Is<UnRegisterAuthKeyEvent>(e => e.PermAuthKeyId == 777 && e.UserId == UserId),
            It.IsAny<string?>()), Times.Once);
        // The device's key is revoked through the device, the inactive and foreign keys are left alone.
        eventBus.Verify(p => p.PublishAsync(
            It.Is<UnRegisterAuthKeyEvent>(e => e.PermAuthKeyId != 777),
            It.IsAny<string?>()), Times.Never);
        eventBus.Verify(p => p.PublishAsync(
            It.Is<SessionRevokedEvent>(e => e.PermAuthKeyId == 0 && e.UserId == UserId &&
                                            e.RevokedPermAuthKeyIdList.Count == 2 &&
                                            e.RevokedPermAuthKeyIdList.Contains(777) &&
                                            e.RevokedPermAuthKeyIdList.Contains(OtherPermAuthKeyId)),
            It.IsAny<string?>()), Times.Once);
    }

    [RequiresMongoDbFact]
    public async Task An_already_deleted_account_is_not_deleted_twice()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var service = CreateService(mongo.Database, commandBus, isDeleted: true);

        await service.DeleteAccountAsync(UserId, string.Empty);

        commandBus.Verify(p => p.PublishAsync(It.IsAny<DeleteAccountCommand>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [RequiresMongoDbTheory]
    // The built-in service users, by id.
    [InlineData(MyTelegramConsts.NotificationServiceUserId, false, false)]
    [InlineData(MyTelegramConsts.DefaultSupportUserId, false, false)]
    [InlineData(MyTelegramConsts.RepliesServiceUserId, false, false)]
    [InlineData(MyTelegramConsts.AnonymousUserId, false, false)]
    // A regular id, but flagged support or a bot.
    [InlineData(UserId, true, false)]
    [InlineData(UserId, false, true)]
    public async Task A_support_or_system_account_is_never_deleted(long userId, bool support, bool bot)
    {
        using var mongo = EmbeddedMongoServer.Start();
        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var service = CreateService(mongo.Database, commandBus, userId: userId, support: support, bot: bot);

        // Even with a deletion already parked for it - the sweeper would otherwise execute that one.
        await service.SchedulePendingAsync(userId, "12222222222", string.Empty, DateTime.UtcNow.AddDays(-1),
            RequestInfo.Empty);

        await service.DeleteAccountAsync(userId, "sweeper");

        commandBus.Verify(p => p.PublishAsync(It.IsAny<DeleteAccountCommand>(), It.IsAny<CancellationToken>()),
            Times.Never);
        commandBus.Verify(p => p.PublishAsync(It.IsAny<UnRegisterDeviceForAuthKeyCommand>(),
            It.IsAny<CancellationToken>()), Times.Never);
        (await service.GetPendingByUserIdAsync(userId)).ShouldBeNull();
    }

    [RequiresMongoDbFact]
    public async Task The_account_help_getSupport_hands_out_is_protected_too()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var service = CreateService(mongo.Database, commandBus, configuredSupportUserId: UserId.ToString());

        await service.DeleteAccountAsync(UserId, "sweeper");

        commandBus.Verify(p => p.PublishAsync(It.IsAny<DeleteAccountCommand>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [RequiresMongoDbFact]
    public async Task A_pending_deletion_is_found_by_the_hash_of_its_confirmphone_link()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var service = CreateService(mongo.Database);

        var document = await service.SchedulePendingAsync(UserId, "12222222222", "reason",
            DateTime.UtcNow.AddDays(7), RequestInfo.Empty with { PermAuthKeyId = OtherPermAuthKeyId });

        document.Hash.ShouldNotBeNullOrEmpty();
        (await service.GetPendingByHashAsync(document.Hash))!.UserId.ShouldBe(UserId);
        (await service.GetPendingByHashAsync("deadbeef")).ShouldBeNull();
        (await service.GetPendingByUserIdAsync(UserId))!.RequestedByPermAuthKeyId.ShouldBe(OtherPermAuthKeyId);

        await service.CancelPendingAsync(UserId);
        (await service.GetPendingByUserIdAsync(UserId)).ShouldBeNull();
    }

    [RequiresMongoDbFact]
    public async Task Only_a_due_deletion_is_claimed_and_a_claimed_one_is_not_handed_out_twice()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var service = CreateService(mongo.Database);
        var now = DateTime.UtcNow;

        await service.SchedulePendingAsync(UserId, "12222222222", string.Empty, now.AddDays(7), RequestInfo.Empty);

        (await service.ClaimNextDuePendingAsync(now, TimeSpan.FromMinutes(5))).ShouldBeNull();

        var due = now.AddDays(8);
        (await service.ClaimNextDuePendingAsync(due, TimeSpan.FromMinutes(5)))!.UserId.ShouldBe(UserId);

        // Still leased: a second pass a minute later must not pick it up again.
        (await service.ClaimNextDuePendingAsync(due.AddMinutes(1), TimeSpan.FromMinutes(5))).ShouldBeNull();

        // The lease expires, so a crashed pass does not park the deletion forever.
        (await service.ClaimNextDuePendingAsync(due.AddMinutes(6), TimeSpan.FromMinutes(5)))!.UserId.ShouldBe(UserId);
    }

    [RequiresMongoDbFact]
    public async Task Wrong_confirmation_codes_are_counted_and_a_new_code_resets_the_counter()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var service = CreateService(mongo.Database);

        await service.SchedulePendingAsync(UserId, "12222222222", string.Empty, DateTime.UtcNow.AddDays(7),
            RequestInfo.Empty);

        (await service.IncrementFailedConfirmCountAsync(UserId)).ShouldBe(1);
        (await service.IncrementFailedConfirmCountAsync(UserId)).ShouldBe(2);

        await service.SetPhoneCodeHashAsync(UserId, "hash");
        var pending = await service.GetPendingByUserIdAsync(UserId);
        pending!.PhoneCodeHash.ShouldBe("hash");
        pending.FailedConfirmCount.ShouldBe(0);
    }

    // ---- Fixtures ------------------------------------------------------------------------------------

    private static RegistrationCooldown CreateCooldown(IMongoDatabase database, IOptionsMonitor<MyTelegramMessengerServerOptions> options)
    {
        var config = new Mock<Microsoft.Extensions.Configuration.IConfiguration>();
        config.Setup(c => c["App:AccessHashSecretKey"]).Returns("unit-test-key");
        return new RegistrationCooldown(database, config.Object, options);
    }

    [RequiresMongoDbFact]
    public async Task Deletion_reserves_only_the_deleted_number_and_preserves_the_longer_spam_deadline()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var jobs = mongo.Database.GetCollection<BsonDocument>("antispam_jobs");
        var limits = mongo.Database.GetCollection<BsonDocument>("registration_cooldowns");
        var cooldown = CreateCooldown(mongo.Database, Mock.Of<IOptionsMonitor<MyTelegramMessengerServerOptions>>(
            x => x.CurrentValue == new MyTelegramMessengerServerOptions()));
        var now = DateTime.UtcNow;
        await jobs.InsertManyAsync([
            new BsonDocument { ["sender"] = UserId, ["state"] = "pending" },
            new BsonDocument { ["sender"] = UserId + 1, ["confirmed_date"] = now }
        ]);
        await CreateService(mongo.Database).DeleteAccountAsync(UserId, "");
        var error = await Should.ThrowAsync<RpcException>(() => cooldown.EnsureAvailableAsync("+1 2222222222"));
        error.RpcError.ErrorCode.ShouldBe(420);
        error.RpcError.Message.ShouldStartWith("FLOOD_WAIT_");
        await cooldown.EnsureAvailableAsync("12222222223");
        var stored = await limits.Find(FilterDefinition<BsonDocument>.Empty).SingleAsync();
        stored.ToString().ShouldNotContain("12222222222");
        stored["expires"].ToUniversalTime().ShouldBe(now.AddDays(3), TimeSpan.FromSeconds(10));

        await jobs.InsertOneAsync(new BsonDocument { ["sender"] = UserId, ["confirmed_date"] = now.AddDays(-1) });
        await cooldown.RecordAsync(UserId, "12222222222", default);
        await cooldown.RecordAsync(UserId + 2, "12222222222", default);
        stored = await limits.Find(FilterDefinition<BsonDocument>.Empty).SingleAsync();
        stored["expires"].ToUniversalTime().ShouldBe(now.AddDays(6), TimeSpan.FromMilliseconds(1));
        await limits.UpdateOneAsync(FilterDefinition<BsonDocument>.Empty, Builders<BsonDocument>.Update.Set("expires", now.AddMinutes(-1)));
        await cooldown.EnsureAvailableAsync("12222222222");
    }

    private static AccountDeletionService CreateService(IMongoDatabase database,
        Mock<ICommandBus>? commandBus = null,
        Mock<IEventBus>? eventBus = null,
        Mock<ITwoFactorService>? twoFactorService = null,
        bool isDeleted = false,
        long userId = UserId,
        bool support = false,
        bool bot = false,
        string? configuredSupportUserId = null)
    {
        var user = new Mock<IUserReadModel>(MockBehavior.Loose);
        user.SetupGet(p => p.UserId).Returns(userId);
        user.SetupGet(p => p.UserName).Returns("glebxdlol");
        user.SetupGet(p => p.PhoneNumber).Returns("12222222222");
        user.SetupGet(p => p.Support).Returns(support);
        user.SetupGet(p => p.Bot).Returns(bot);
        user.SetupGet(p => p.IsDeleted).Returns(isDeleted ? true : null);
        user.SetupGet(p => p.Usernames).Returns([
            new UsernameInfo { Username = "glebxdlol", Editable = true, Active = true },
            new UsernameInfo { Username = "blockchain", Editable = false, Active = true }
        ]);

        var userAppService = new Mock<IUserAppService>(MockBehavior.Loose);
        userAppService.Setup(p => p.GetAsync(It.IsAny<long?>())).ReturnsAsync(user.Object);

        var device = new Mock<IDeviceReadModel>(MockBehavior.Loose);
        device.SetupGet(p => p.PermAuthKeyId).Returns(OtherPermAuthKeyId);
        device.SetupGet(p => p.TempAuthKeyId).Returns(556);

        var queryProcessor = new Mock<IQueryProcessor>(MockBehavior.Loose);
        queryProcessor.Setup(p => p.ProcessAsync(It.IsAny<GetDeviceByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([device.Object]);

        var serverOptions = new MyTelegramMessengerServerOptions { SupportUserId = configuredSupportUserId! };
        var options = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>(MockBehavior.Loose);
        options.SetupGet(p => p.CurrentValue).Returns(serverOptions);

        return new AccountDeletionService(database,
            (commandBus ?? new Mock<ICommandBus>(MockBehavior.Loose)).Object,
            queryProcessor.Object,
            (eventBus ?? new Mock<IEventBus>(MockBehavior.Loose)).Object,
            (twoFactorService ?? new Mock<ITwoFactorService>(MockBehavior.Loose)).Object,
            new Mock<IPassportValueStore>(MockBehavior.Loose).Object,
            new Mock<IPassportErrorStore>(MockBehavior.Loose).Object,
            new Mock<IPassportVerificationStore>(MockBehavior.Loose).Object,
            userAppService.Object,
            options.Object,
            new Mock<ILogger<AccountDeletionService>>(MockBehavior.Loose).Object,
            CreateCooldown(database, options.Object));
    }
}
