
namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>See https://corefork.telegram.org/method/account.deleteWebBrowserSettingsExceptions</summary>
internal sealed class DeleteWebBrowserSettingsExceptionsHandler(Services.WebBrowserSettingsService browser)
    : RpcResultObjectHandler<RequestDeleteWebBrowserSettingsExceptions, IWebBrowserSettings>
{
    protected override async Task<IWebBrowserSettings> HandleCoreAsync(IRequestInput input, RequestDeleteWebBrowserSettingsExceptions obj)
        => (await browser.ChangeAsync(input, state => state.Clear())).Settings;
}
