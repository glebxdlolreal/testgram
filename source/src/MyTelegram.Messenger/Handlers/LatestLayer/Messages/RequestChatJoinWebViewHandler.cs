using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>See https://corefork.telegram.org/method/messages.requestChatJoinWebView</summary>
internal sealed class RequestChatJoinWebViewHandler(BotGuardService guard)
    : RpcResultObjectHandler<RequestRequestChatJoinWebView, IWebViewResult>
{
    protected override async Task<IWebViewResult> HandleCoreAsync(IRequestInput input, RequestRequestChatJoinWebView obj)
    {
        WebAppInitDataBuilder.ValidateThemeParamsOrThrow(obj.ThemeParams);
        return await guard.OpenAsync(input, obj.QueryId);
    }
}
