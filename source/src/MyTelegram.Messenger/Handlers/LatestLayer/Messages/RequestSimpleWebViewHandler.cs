using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Open a <a href="https://corefork.telegram.org/bots/webapps">bot mini app</a>.
/// Possible errors
/// Code Type Description
/// 400 BOT_INVALID This is not a valid bot.
/// 400 URL_INVALID Invalid URL provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.requestSimpleWebView"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class RequestSimpleWebViewHandler(
    IBotWriteAccessService botWriteAccessService,
    IUserAppService userAppService,
    IWebViewSessionStore webViewSessionStore,
    ILayeredService<IWebViewResultUrlResponseConverter> webViewResultsLayeredService) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestRequestSimpleWebView, MyTelegram.Schema.IWebViewResult>
{
    protected override async Task<MyTelegram.Schema.IWebViewResult> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestRequestSimpleWebView obj)
    {
        WebAppInitDataBuilder.ValidateThemeParamsOrThrow(obj.ThemeParams);

        var botReadModel = await botWriteAccessService.ResolveValidBotAsync(input, obj.Bot);

        if (!string.IsNullOrEmpty(obj.Url) &&
            !(Uri.TryCreate(obj.Url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps))
        {
            RpcErrors.RpcErrors400.UrlInvalid.ThrowRpcError();
        }

        var baseUrl = await webViewSessionStore.ResolveBotUrlAsync(botReadModel.UserId, obj.Url);
        if (baseUrl == null)
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        }

        var user = await userAppService.GetAsync(input.UserId);
        var (botToken, sameOrigin) = await webViewSessionStore.GetLaunchSettingsAsync(botReadModel.UserId);
        var allowsWrite = await botWriteAccessService.CanSendAsync(input.UserId, botReadModel.UserId);

        var signedUrl = baseUrl!;
        if (user != null)
        {
            var initData = WebAppInitDataBuilder.BuildInitData(
                user,
                CurrentDate,
                botToken,
                startParam: obj.StartParam,
                allowsWriteToPm: allowsWrite);
            signedUrl = WebAppInitDataBuilder.AppendInitDataFragment(baseUrl!, initData);
        }

        // A simple webview cannot post messages back to a chat, so query_id stays unset.
        var result = new TWebViewResultUrl
        {
            Url = signedUrl,
            SameOrigin = sameOrigin,
            Fullsize = !obj.Compact && !obj.Fullscreen,
            Fullscreen = obj.Fullscreen
        };

        return webViewResultsLayeredService.GetConverter(input.Layer).ToLayeredData(result);
    }
}
