using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Open a <a href="https://corefork.telegram.org/api/bots/webapps#main-mini-apps">Main Mini App</a>.
/// Possible errors
/// Code Type Description
/// 400 BOT_INVALID This is not a valid bot.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.requestMainWebView"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class RequestMainWebViewHandler(
    IBotWriteAccessService botWriteAccessService,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IWebViewSessionStore webViewSessionStore,
    ITopPeerUsageRecorder topPeerUsageRecorder,
    ILayeredService<IWebViewResultUrlResponseConverter> webViewResultsLayeredService) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestRequestMainWebView, MyTelegram.Schema.IWebViewResult>
{
    protected override async Task<MyTelegram.Schema.IWebViewResult> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestRequestMainWebView obj)
    {
        WebAppInitDataBuilder.ValidateThemeParamsOrThrow(obj.ThemeParams);

        var botReadModel = await botWriteAccessService.ResolveValidBotAsync(input, obj.Bot);

        // Only bots that actually declare a main mini app expose the "Open App" button.
        if (!botReadModel.BotHasMainApp && botReadModel.UserId != MyTelegramConsts.BotFatherUserId)
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        }

        await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        var (baseUrl, mode) = await webViewSessionStore.ResolveMainAppAsync(botReadModel.UserId);
        if (baseUrl == null)
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        }

        var user = await userAppService.GetAsync(input.UserId);
        var (botToken, sameOrigin) = await webViewSessionStore.GetLaunchSettingsAsync(botReadModel.UserId);
        var channel = peer.PeerType == PeerType.Channel ? await channelAppService.GetAsync((long?)peer.PeerId) : null;
        var chatType = WebAppInitDataBuilder.ResolveChatType(peer, input.UserId, botReadModel.UserId, channel);
        var chatInstance = WebAppInitDataBuilder.ComputeChatInstance(botReadModel.UserId, peer, botToken);
        var allowsWrite = await botWriteAccessService.CanSendAsync(input.UserId, botReadModel.UserId);

        var signedUrl = baseUrl!;
        if (user != null)
        {
            var initData = WebAppInitDataBuilder.BuildInitData(
                user,
                CurrentDate,
                botToken,
                chatType: chatType,
                chatInstance: chatInstance,
                startParam: obj.StartParam,
                allowsWriteToPm: allowsWrite);
            signedUrl = WebAppInitDataBuilder.AppendInitDataFragment(baseUrl!, initData);
            if (botReadModel.UserId == MyTelegramConsts.BotFatherUserId)
            {
                signedUrl += $"&tgWebAppVersion=9.6&tgWebAppPlatform={Uri.EscapeDataString(obj.Platform)}";
            }
        }

        await topPeerUsageRecorder.RecordAsync(input.UserId, TopPeerCategory.BotsApp, PeerType.User,
            botReadModel.UserId);

        // Per TDLib WebAppManager.cpp (RequestMainWebViewQuery): query_id MUST be unset (0),
        // and fullsize controls Compact vs FullSize mode when not fullscreen.
        var fullscreen = obj.Fullscreen || (!obj.Compact && mode == "fullscreen");
        var result = new TWebViewResultUrl
        {
            Url = signedUrl,
            SameOrigin = sameOrigin,
            Fullsize = !obj.Compact && !fullscreen && mode != "compact",
            Fullscreen = fullscreen
        };

        return webViewResultsLayeredService.GetConverter(input.Layer).ToLayeredData(result);
    }
}
