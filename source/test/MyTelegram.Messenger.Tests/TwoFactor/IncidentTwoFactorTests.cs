extern alias CommandServer;

using EventFlow;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.User;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Passport;
using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Messenger.Tests.Stats;
using Incident = CommandServer::MyTelegram.Messenger.CommandServer.Maintenance.IncidentAccountCommand;
using Notifications = CommandServer::MyTelegram.Messenger.CommandServer.BackgroundServices.TwoFactorRecoveryNotifications;

namespace MyTelegram.Messenger.Tests.TwoFactor;

public sealed class IncidentTwoFactorTests(MongoFixture fixture) : IClassFixture<MongoFixture>
{
    [RequiresMongoDbFact]
    public async Task RequiresIndependentReviewAndNeverReplaysAgainstAnotherPassword()
    {
        const long uid = 2050081;
        var db = fixture.Server!.Database;
        var bus = new Mock<ICommandBus>();
        var values = new Mock<IPassportValueStore>();
        var service = new TwoFactorService(db, Mock.Of<ICacheManager<SrpSessionCache>>(), bus.Object,
            values: values.Object, errors: new PassportErrorStore(db), verifications: new PassportVerificationStore(db));
        var user = new BsonDocument
        {
            ["_id"] = UserId.Create(uid).Value, ["UserId"] = uid, ["Bot"] = false,
            ["Support"] = false, ["HasPassword"] = true
        };
        var ticket = Guid.NewGuid().ToString("D");
        Task Run(string mode = "apply") => Incident.ProcessResetAsync(db, service, user, "ops/a", mode, ticket, true);
        await service.SetPasswordAsync(uid, new byte[32], new byte[32], new byte[256], null);
        var version = (await service.GetPasswordAsync(uid))!.PasswordUpdatedAt!.Value;
        await service.StartPasswordResetAsync(uid, version);
        var (temporary, _) = await service.CreateTmpPasswordAsync(uid, 3600);
        var reviews = db.GetCollection<BsonDocument>("incident-two-factor-owner-reviews");
        var journal = db.GetCollection<BsonDocument>(Incident.ResetJournal);
        await Run("status");
        await Should.ThrowAsync<InvalidOperationException>(() => Run());
        var review = new BsonDocument
        {
            ["_id"] = ticket, ["User"] = uid, ["Operator"] = "ops/a", ["Reviewer"] = "ops/b",
            ["OwnerVerified"] = true, ["Approved"] = true, ["PassportLossAccepted"] = true,
            ["PasswordUpdatedAt"] = version, ["ReviewedAt"] = DateTime.UtcNow
        };
        foreach (var bad in new BsonDocument
                 {
                     ["User"] = uid + 1, ["Reviewer"] = "ops/a", ["Operator"] = "ops/b",
                     ["ReviewedAt"] = DateTime.UtcNow.AddHours(-1), ["PasswordUpdatedAt"] = version.AddDays(-1),
                     ["OwnerVerified"] = false, ["PassportLossAccepted"] = false
                 })
        {
            var invalid = review.DeepClone().AsBsonDocument;
            invalid[bad.Name] = bad.Value;
            await reviews.ReplaceOneAsync(x => x["_id"] == ticket, invalid, new ReplaceOptions { IsUpsert = true });
            await Should.ThrowAsync<InvalidOperationException>(() => Run());
        }
        await reviews.ReplaceOneAsync(x => x["_id"] == ticket, review);
        user["Support"] = true;
        await Should.ThrowAsync<InvalidOperationException>(() => Run());
        user["Support"] = false;
        (await journal.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).ShouldBe(0);
        (await service.HasPasswordAsync(uid)).ShouldBeTrue();

        values.SetupSequence(v => v.DeleteAllAsync(uid)).Throws(new IOException()).Returns(Task.CompletedTask);
        await Should.ThrowAsync<IOException>(() => Run());
        (await service.HasPasswordAsync(uid)).ShouldBeFalse();
        (await service.ValidateTmpPasswordAsync(uid, temporary)).ShouldBeFalse();
        await Should.ThrowAsync<InvalidOperationException>(() => Run());
        await journal.UpdateOneAsync(x => x["_id"] == ticket,
            Builders<BsonDocument>.Update.Set("LeaseUntil", DateTime.UtcNow.AddMinutes(-1)));
        await Run();
        await Should.ThrowAsync<InvalidOperationException>(() => Run("verify"));
        user["HasPassword"] = false;
        await Run("verify");
        var messages = new Mock<IMessageAppService>();
        for (var i = 0; i < 2; i++)
        {
            using var notifications = new Notifications(db, messages.Object, NullLogger<Notifications>.Instance);
            await notifications.StartAsync(default);
            await notifications.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        }
        messages.Verify(x => x.SendMessageAsync(It.Is<List<SendMessageInput>>(items =>
            items.Count == 1 && items[0].ToPeer.PeerId == uid && items[0].RequestInfo.AuthKeyId == 0)), Times.Once);
        bus.Verify(x => x.PublishAsync(It.Is<UpdateUserHasPasswordCommand>(c => !c.HasPassword),
            It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        await service.SetPasswordAsync(uid, new byte[32], new byte[32], new byte[256], "new");
        user["HasPassword"] = true;
        await Should.ThrowAsync<InvalidOperationException>(() => Run());
        (await service.GetPasswordAsync(uid))!.Hint.ShouldBe("new");
    }
}
