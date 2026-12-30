using MyTelegram.Messenger.Services.Bots;
using Request = MyTelegram.Schema.Ephemeral.RequestSendMessage;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Ephemeral;

/// <summary>See https://corefork.telegram.org/method/ephemeral.sendMessage</summary>
internal sealed class SendMessageHandler(EphemeralService service) : RpcResultObjectHandler<Request, IUpdates>
{
    protected override Task<IUpdates> HandleCoreAsync(IRequestInput input, Request obj) =>
        service.SendAsync(input, obj);
}
