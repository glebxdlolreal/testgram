
namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>See https://core.telegram.org/method/account.getWebBrowserSettings</summary>
internal sealed class GetWebBrowserSettingsHandler(Services.WebBrowserSettingsService browser)
    : RpcResultObjectHandler<RequestGetWebBrowserSettings, IWebBrowserSettings>
{
    protected override Task<IWebBrowserSettings> HandleCoreAsync(IRequestInput input, RequestGetWebBrowserSettings obj)
        => browser.GetAsync(input.UserId, obj.Hash);
}
