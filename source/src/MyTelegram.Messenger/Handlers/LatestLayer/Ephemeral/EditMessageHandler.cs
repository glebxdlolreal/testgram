using MyTelegram.Messenger.Services.Bots;
using Request = MyTelegram.Schema.Ephemeral.RequestEditMessage;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Ephemeral;

/// <summary>See https://corefork.telegram.org/method/ephemeral.editMessage</summary>
internal sealed class EditMessageHandler(EphemeralService service) : RpcResultObjectHandler<Request, IUpdates>
{
    protected override Task<IUpdates> HandleCoreAsync(IRequestInput input, Request obj) =>
        service.EditAsync(input, obj);
}
