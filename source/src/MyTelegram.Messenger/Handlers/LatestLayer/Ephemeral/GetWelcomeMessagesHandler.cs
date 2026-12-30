using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Schema.Ephemeral;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Ephemeral;

/// <summary>See https://corefork.telegram.org/method/ephemeral.getWelcomeMessages</summary>
internal sealed class GetWelcomeMessagesHandler(EphemeralService service)
    : RpcResultObjectHandler<RequestGetWelcomeMessages, IWelcomeMessages>
{
    protected override Task<IWelcomeMessages> HandleCoreAsync(IRequestInput input, RequestGetWelcomeMessages obj) =>
        service.GetWelcomeAsync(input, obj);
}
