using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Schema.Ephemeral;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Ephemeral;

/// <summary>See https://corefork.telegram.org/method/ephemeral.deleteAllWelcomeMessages</summary>
internal sealed class DeleteAllWelcomeMessagesHandler(EphemeralService service)
    : RpcResultObjectHandler<RequestDeleteAllWelcomeMessages, IBool>
{
    protected override Task<IBool> HandleCoreAsync(IRequestInput input, RequestDeleteAllWelcomeMessages obj) =>
        service.DeleteWelcomeAsync(input, obj.Peer, null);
}
