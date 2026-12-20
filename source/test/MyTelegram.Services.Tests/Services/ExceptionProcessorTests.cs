using Microsoft.Extensions.Logging;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.EventBus;
using MyTelegram.Schema;
using MyTelegram.Services.Services;

namespace MyTelegram.Services.Tests.Services;

public class ExceptionProcessorTests
{
    [Fact]
    public async Task HandleExceptionAsync_ShouldLogClientRpcErrorsAsWarning_AndSendRpcError()
    {
        var logger = new TestLogger<ExceptionProcessor>();
        var objectMessageSender = new Mock<IObjectMessageSender>();
        var eventBus = new Mock<IEventBus>();
        TRpcResult? sentResult = null;

        objectMessageSender
            .Setup(s => s.SendMessageToPeerAsync(It.IsAny<RequestInfo>(), It.IsAny<TRpcResult>()))
            .Callback<RequestInfo, TRpcResult>((_, result) => sentResult = result)
            .Returns(Task.CompletedTask);

        var input = new RequestInput(
            "connection",
            ConnectionType.Generic,
            Guid.NewGuid(),
            0x2efe1722,
            7642812086519253612,
            309,
            2091001,
            -5765431725600661026,
            -8536330271488447713,
            224,
            1779480857859,
            DeviceType.Desktop,
            "2.26.13.4",
            9113609876595645565,
            8709748734689880470);

        var sut = new ExceptionProcessor(logger, objectMessageSender.Object, eventBus.Object);

        await sut.HandleExceptionAsync(
            new RpcException(RpcErrors.RpcErrors400.CallAlreadyDeclined),
            input,
            requestData: null,
            handlerName: "ConfirmCallHandler");

        logger.Entries.ShouldContain(e =>
            e.LogLevel == LogLevel.Warning &&
            e.Message.Contains("CALL_ALREADY_DECLINED", StringComparison.Ordinal));
        logger.Entries.ShouldNotContain(e => e.LogLevel == LogLevel.Error);

        sentResult.ShouldNotBeNull();
        sentResult.ReqMsgId.ShouldBe(input.ReqMsgId);
        var rpcError = sentResult.Result.ShouldBeOfType<TRpcError>();
        rpcError.ErrorCode.ShouldBe(RpcErrors.RpcErrors400.CallAlreadyDeclined.ErrorCode);
        rpcError.ErrorMessage.ShouldBe(RpcErrors.RpcErrors400.CallAlreadyDeclined.Message);
    }

    [Fact]
    public async Task Flood_errors_do_not_log_request_content()
    {
        var logger = new TestLogger<ExceptionProcessor>();
        var processor = new ExceptionProcessor(logger, Mock.Of<IObjectMessageSender>(), Mock.Of<IEventBus>());
        var error = Assert.Throws<RpcException>(() => RpcErrors.RpcErrors420.FloodWaitX.ThrowRpcError(3));
        await processor.HandleExceptionAsync(error, Mock.Of<IRequestInput>(),
            new Schema.Messages.RequestSendMessage { Message = "private text" }, "SendMessageHandler");
        logger.Entries.ShouldContain(e => e.Message.Contains("FLOOD_WAIT_3"));
        logger.Entries.ShouldNotContain(e => e.HasRequestData || e.Message.Contains("private text"));
    }

    [Fact]
    public async Task Quarantined_login_returns_reset_signal_without_logging_wrapped_credentials()
    {
        var logger = new TestLogger<ExceptionProcessor>();
        var sender = new Mock<IObjectMessageSender>();
        var sut = new ExceptionProcessor(logger, sender.Object, Mock.Of<IEventBus>());
        var input = new RequestInput("test", ConnectionType.Generic, Guid.NewGuid(), 0, 1, 1,
            42, 11, 12, 237, 0, DeviceType.Android, "127.0.0.1", 1, 0);
        var request = new RequestInvokeWithoutUpdates { Query = new Schema.Auth.RequestSignIn { PhoneCode = "test" } };
        await sut.HandleExceptionAsync(new RpcException(RpcErrors.RpcErrors406.AuthKeyDuplicated),
            input, request, "SignInHandler");
        sender.Verify(s => s.SendMessageToPeerAsync(It.IsAny<RequestInfo>(), It.Is<TRpcResult>(r =>
            ((TRpcError)r.Result).ErrorCode == 406 && ((TRpcError)r.Result).ErrorMessage == "AUTH_KEY_DUPLICATED")));
        logger.Entries.ShouldContain(e => e.Message.Contains("AUTH_KEY_DUPLICATED"));
        logger.Entries.ShouldNotContain(e => e.HasRequestData);
    }

    private sealed class TestLogger<T> : ILogger<T>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NoopDisposable.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var hasRequestData = state is IEnumerable<KeyValuePair<string, object?>> fields &&
                fields.Any(f => f.Key.TrimStart('@') == "RequestData" && f.Value != null);
            Entries.Add(new LogEntry(logLevel, formatter(state, exception), exception, hasRequestData));
        }
    }

    private sealed record LogEntry(LogLevel LogLevel, string Message, Exception? Exception, bool HasRequestData);

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();

        public void Dispose()
        {
        }
    }
}
