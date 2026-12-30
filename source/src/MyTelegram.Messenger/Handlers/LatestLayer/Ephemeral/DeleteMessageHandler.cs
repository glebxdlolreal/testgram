using MyTelegram.Messenger.Services.Bots;
using Request = MyTelegram.Schema.Ephemeral.RequestDeleteMessage;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Ephemeral;

/// <summary>See https://corefork.telegram.org/method/ephemeral.deleteMessage</summary>
internal sealed class DeleteMessageHandler(EphemeralService service) : RpcResultObjectHandler<Request, IBool>
{
    protected override Task<IBool> HandleCoreAsync(IRequestInput input, Request obj) =>
        service.DeleteAsync(input, obj);
}
