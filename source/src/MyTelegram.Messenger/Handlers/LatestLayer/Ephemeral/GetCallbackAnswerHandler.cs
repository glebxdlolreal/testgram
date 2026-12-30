using MyTelegram.Messenger.Services.Bots;
using Request = MyTelegram.Schema.Ephemeral.RequestGetCallbackAnswer;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Ephemeral;

/// <summary>See https://corefork.telegram.org/method/ephemeral.getCallbackAnswer</summary>
internal sealed class GetCallbackAnswerHandler(EphemeralService service) : RpcResultObjectHandler<Request, Schema.Messages.IBotCallbackAnswer>
{
    protected override Task<Schema.Messages.IBotCallbackAnswer> HandleCoreAsync(IRequestInput input, Request obj) =>
        service.CallbackAsync(input, obj);
}
