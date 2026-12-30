using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Schema.Ephemeral;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Ephemeral;

/// <summary>See https://corefork.telegram.org/method/ephemeral.deleteWelcomeMessage</summary>
internal sealed class DeleteWelcomeMessageHandler(EphemeralService service)
    : RpcResultObjectHandler<RequestDeleteWelcomeMessage, IBool>
{
    protected override Task<IBool> HandleCoreAsync(IRequestInput input, RequestDeleteWelcomeMessage obj) =>
        service.DeleteWelcomeAsync(input, obj.Peer, obj.Id);
}
