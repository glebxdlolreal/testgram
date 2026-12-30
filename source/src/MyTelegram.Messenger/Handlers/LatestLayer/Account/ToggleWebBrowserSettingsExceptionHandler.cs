
namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>See https://corefork.telegram.org/method/account.toggleWebBrowserSettingsException</summary>
internal sealed class ToggleWebBrowserSettingsExceptionHandler(Services.WebBrowserSettingsService browser)
    : RpcResultObjectHandler<RequestToggleWebBrowserSettingsException, IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestToggleWebBrowserSettingsException obj)
        => (await browser.ChangeAsync(input, state => [state.Toggle(obj)])).Updates;
}
