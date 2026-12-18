extern alias CommandServer;
using EventFlow.Aggregates.ExecutionResults;
using Moq;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Device;
using MyTelegram.Messenger.Services.ApiApps;
using MyTelegram.Messenger.Services.Auth;
using MyTelegram.Services.Services;
using Xunit;
using Processor = CommandServer::MyTelegram.Messenger.CommandServer.BackgroundServices.NewDeviceCreatedEventDataProcessor;

namespace MyTelegram.Messenger.Tests.Account;

public class DeviceReconnectionTests
{
    [Theory]
    [InlineData(120, false)]
    [InlineData(0, false)]
    [InlineData(120, true)]
    [InlineData(0, true)]
    public async Task Metadata_only_updates_registered_owner_or_fresh_unbound_device(long user, bool allowed)
    {
        var guard = new Mock<IAuthKeyBindingGuard>(MockBehavior.Strict);
        var queue = new Mock<IQueuedCommandExecutor<DeviceAggregate, DeviceId, IExecutionResult>>();
        var result = allowed ? Task.CompletedTask :
            Task.FromException(new RpcException(RpcErrors.RpcErrors401.AuthKeyUnregistered));
        if (user == 0)
            guard.Setup(g => g.EnsureCanBindAsync(42, 0, It.IsAny<CancellationToken>())).Returns(result);
        else
            guard.Setup(g => g.EnsureActiveAsync(42, user, It.IsAny<CancellationToken>())).Returns(result);
        var processor = new Processor(queue.Object, Mock.Of<IApiAppService>(), guard.Object);
        await processor.ProcessAsync(new NewDeviceCreatedEvent(RequestInfo.Empty, 42, 101, user,
            1, "app", "1", 1, false, false, "model", "os", "1", "en", "", "en", "", 237, null));
        guard.VerifyAll();
        queue.Verify(q => q.Enqueue(It.IsAny<CreateDeviceCommand>()), allowed ? Times.Once() : Times.Never());
    }
}
