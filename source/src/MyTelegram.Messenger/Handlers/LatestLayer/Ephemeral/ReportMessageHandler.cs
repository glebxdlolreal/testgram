using MyTelegram.Messenger.Services.Bots;
using Request = MyTelegram.Schema.Ephemeral.RequestReportMessage;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Ephemeral;

/// <summary>See https://core.telegram.org/method/ephemeral.reportMessage</summary>
internal sealed class ReportMessageHandler(EphemeralService service) : RpcResultObjectHandler<Request, IReportResult>
{
    protected override Task<IReportResult> HandleCoreAsync(IRequestInput input, Request obj) =>
        service.ReportAsync(input, obj);
}
