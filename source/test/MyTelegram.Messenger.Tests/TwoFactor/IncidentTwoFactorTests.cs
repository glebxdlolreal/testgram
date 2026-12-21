extern alias CommandServer;

using EventFlow;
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

namespace MyTelegram.Messenger.Tests.TwoFactor;

public sealed class IncidentTwoFactorTests(MongoFixture fixture) : IClassFixture<MongoFixture>
{
    [RequiresMongoDbFact]
    public async Task RemovesPasswordWithoutReviewOrVersionBinding()
    {
        const long uid = 2050081;
        var db = fixture.Server!.Database;
        var bus = new Mock<ICommandBus>();
        var values = new Mock<IPassportValueStore>();
        var service = new TwoFactorService(db, Mock.Of<ICacheManager<SrpSessionCache>>(), bus.Object,
            values: values.Object, errors: new PassportErrorStore(db), verifications: new PassportVerificationStore(db));
        await service.SetPasswordAsync(uid, new byte[32], new byte[32], new byte[256], null);
        var version = (await service.GetPasswordAsync(uid))!.PasswordUpdatedAt!.Value;
        await service.StartPasswordResetAsync(uid, version);
        var (temporary, _) = await service.CreateTmpPasswordAsync(uid, 3600);
        await Incident.ProcessResetAsync(db, service, uid, "status", null);
        (await service.HasPasswordAsync(uid)).ShouldBeTrue();

        await Incident.ProcessResetAsync(db, service, uid, "apply", Guid.NewGuid().ToString("D"));
        (await service.HasPasswordAsync(uid)).ShouldBeFalse();
        (await service.ValidateTmpPasswordAsync(uid, temporary)).ShouldBeFalse();
        values.Verify(x => x.DeleteAllAsync(uid), Times.Once);
        bus.Verify(x => x.PublishAsync(It.Is<UpdateUserHasPasswordCommand>(c => !c.HasPassword),
            It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }
}
