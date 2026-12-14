using EventFlow;
using EventFlow.Aggregates.ExecutionResults;
using Moq;
using MyTelegram.Domain.Aggregates.Updates;

namespace MyTelegram.Messenger.Tests;

internal static class UpdateTestBus
{
    internal static ICommandBus Create()
    {
        var bus = new Mock<ICommandBus>();
        bus.Setup(b => b.PublishAsync(It.IsAny<CreateUpdatesCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ExecutionResult.Success());
        return bus.Object;
    }
}
