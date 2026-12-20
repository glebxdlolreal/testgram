using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.Core;
using MyTelegram.EventBus;
using MyTelegram.Schema;
using MyTelegram.Services.Services;

namespace MyTelegram.Services.Tests.Services;

public class RpcAdmissionTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Ownership_precedes_state_and_only_unique_requests_spend_quota(bool active, bool unique)
    {
        var handler = new Mock<IObjectHandler>();
        handler.As<IDistinctObjectHandler>();
        var target = handler.Object;
        var handlers = new Mock<IHandlerHelper>();
        handlers.Setup(h => h.TryGetHandler(It.IsAny<uint>(), out target)).Returns(true);
        var answers = new Mock<IRpcAnswerStore>();
        var guard = new Mock<IRpcSessionGuard>();
        guard.Setup(g => g.ValidateSessionAsync(It.IsAny<IRequestInput>(), It.IsAny<IObject>()))
            .Returns(() =>
            {
                if (!active) RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
                return ValueTask.FromResult(true);
            });
        var requests = new Mock<IRequestHelper>();
        requests.Setup(r => r.CheckRequestAsync(It.IsAny<IRequestInput>())).ReturnsAsync(unique);
        var flood = new Mock<IRpcFloodLimiter>();
        flood.Setup(f => f.CheckAsync(42, It.IsAny<IObject>())).Returns(() =>
        {
            RpcErrors.RpcErrors420.FloodWaitX.ThrowRpcError(3);
            return Task.CompletedTask;
        });
        var sender = new Mock<IObjectMessageSender>();
        var validator = new Mock<IFromMessageContextValidator>();
        var errors = new ExceptionProcessor(NullLogger<ExceptionProcessor>.Instance, sender.Object, Mock.Of<IEventBus>());
        var processor = new Processor(handlers.Object, sender.Object, errors, requests.Object, validator.Object,
            answers.Object, guard.Object, flood.Object);
        await processor.ProcessAsync(new DataReceivedEvent("test", ConnectionType.Generic, Guid.NewGuid(),
            1, 42, 123, 1, 9, 10, default, 237, 0, DeviceType.Android, "127.0.0.1", 11, 12));

        answers.Verify(a => a.MarkRunningAsync(9, 123), unique ? Times.Once() : Times.Never());
        requests.Verify(r => r.CheckRequestAsync(It.IsAny<IRequestInput>()), active ? Times.Once() : Times.Never());
        flood.Verify(f => f.CheckAsync(42, It.IsAny<IObject>()), unique ? Times.Once() : Times.Never());
        requests.Verify(r => r.ReleaseRequest(It.IsAny<IRequestInput>()), unique ? Times.Once() : Times.Never());
        handler.Verify(h => h.HandleAsync(It.IsAny<IRequestInput>(), It.IsAny<IObject>()), Times.Never);
        validator.Verify(v => v.ValidateAsync(It.IsAny<IRequestInput>(), It.IsAny<IObject>()), Times.Never);
        if (unique)
            sender.Verify(s => s.SendMessageToPeerAsync(It.IsAny<RequestInfo>(), It.Is<TRpcResult>(r =>
                r.ReqMsgId == 123 && ((TRpcError)r.Result).ErrorCode == 420 &&
                ((TRpcError)r.Result).ErrorMessage == "FLOOD_WAIT_3")), Times.Once);
    }

    private sealed class Processor(IHandlerHelper handlers, IObjectMessageSender sender, IExceptionProcessor errors,
        IRequestHelper requests, IFromMessageContextValidator validator, IRpcAnswerStore answers,
        IRpcSessionGuard guard, IRpcFloodLimiter limiter)
        : DefaultDataProcessor<DataReceivedEvent>(handlers, sender, NullLogger<DefaultDataProcessor<DataReceivedEvent>>.Instance,
            errors, requests, Mock.Of<IInvokeAfterMsgProcessor>(), [validator], answers, guard, limiter)
    {
        protected override IObject GetData(DataReceivedEvent obj) =>
            new RequestInvokeWithoutUpdates { Query = new Schema.Messages.RequestSendMessage() };
    }
}
