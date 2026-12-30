
namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>See https://corefork.telegram.org/method/account.updateWebBrowserSettings</summary>
internal sealed class UpdateWebBrowserSettingsHandler(Services.WebBrowserSettingsService browser)
    : RpcResultObjectHandler<RequestUpdateWebBrowserSettings, IWebBrowserSettings>
{
    protected override async Task<IWebBrowserSettings> HandleCoreAsync(IRequestInput input, RequestUpdateWebBrowserSettings obj)
    {
        return (await browser.ChangeAsync(input, state =>
        {
            state.External = obj.OpenExternalBrowser;
            state.CloseButton = obj.DisplayCloseButton;
            return [new TUpdateWebBrowserSettings
            {
                OpenExternalBrowser = state.External, DisplayCloseButton = state.CloseButton
            }];
        })).Settings;
    }
}
