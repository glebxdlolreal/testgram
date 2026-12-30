
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Schema.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// <see href="https://corefork.telegram.org/method/bots.editAccessSettings"/>
/// </summary>
internal sealed class EditAccessSettingsHandler(ManagedBotAccess access) : RpcResultObjectHandler<RequestEditAccessSettings, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestEditAccessSettings obj)
    {
        await access.EditAsync(input, obj);
        return new TBoolTrue();
    }
}
