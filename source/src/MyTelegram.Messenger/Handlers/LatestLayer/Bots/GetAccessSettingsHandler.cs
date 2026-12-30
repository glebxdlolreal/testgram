
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Schema.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// <see href="https://corefork.telegram.org/method/bots.getAccessSettings"/>
/// </summary>
internal sealed class GetAccessSettingsHandler(ManagedBotAccess access) : RpcResultObjectHandler<RequestGetAccessSettings, IAccessSettings>
{
    protected override Task<IAccessSettings> HandleCoreAsync(IRequestInput input, RequestGetAccessSettings obj)
        => access.GetAsync(input, obj.Bot);
}
