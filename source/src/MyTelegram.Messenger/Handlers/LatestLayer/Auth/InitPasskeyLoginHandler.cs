using MyTelegram.Messenger.Services.ApiApps;
using MyTelegram.Messenger.Services.Passkey;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>
/// Initialize passkey login.
/// Possible errors: 400 API_ID_INVALID
/// <para><c>See <a href="https://corefork.telegram.org/method/auth.initPasskeyLogin"/> </c></para>
/// </summary>
internal sealed class InitPasskeyLoginHandler(
    IPasskeyService passkeyService,
    IApiAppService apiAppService) : RpcResultObjectHandler<MyTelegram.Schema.Auth.RequestInitPasskeyLogin, MyTelegram.Schema.Auth.IPasskeyLoginOptions>, IObjectHandler
{
    protected override async Task<MyTelegram.Schema.Auth.IPasskeyLoginOptions> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Auth.RequestInitPasskeyLogin obj)
    {
        await apiAppService.ValidateAuthAppAsync(obj.ApiId, obj.ApiHash, checkPublishedFlood: false);
        var json = await passkeyService.CreateLoginOptionsAsync();
        return new TPasskeyLoginOptions { Options = new TDataJSON { Data = json } };
    }
}
