using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Open a <a href="https://corefork.telegram.org/bots/webapps">bot mini app</a>, sending over user information after user confirmation.After calling this method, until the user closes the webview, <a href="https://corefork.telegram.org/method/messages.prolongWebView">messages.prolongWebView</a> must be called every 60 seconds.
/// Possible errors
/// Code Type Description
/// 400 BOT_INVALID This is not a valid bot.
/// 400 BOT_WEBVIEW_DISABLED A webview cannot be opened in the specified conditions: emitted for example if <code>from_bot_menu</code> or <code>url</code> are set and <code>peer</code> is not the chat with the bot.
/// 403 CHAT_WRITE_FORBIDDEN You can't write in this chat.
/// 400 INPUT_USER_DEACTIVATED The specified user was deleted.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 403 PRIVACY_PREMIUM_REQUIRED You need a <a href="https://corefork.telegram.org/api/premium">Telegram Premium subscription</a> to send a message to this user.
/// 400 SEND_AS_PEER_INVALID You can't send messages as the specified peer.
/// 400 THEME_PARAMS_INVALID The specified <code>theme_params</code> field is invalid.
/// 400 URL_INVALID Invalid URL provided.
/// 400 YOU_BLOCKED_USER You blocked this user.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.requestWebView"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class RequestWebViewHandler(
    IBotWriteAccessService botWriteAccessService,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IWebViewSessionStore webViewSessionStore,
    ITopPeerUsageRecorder topPeerUsageRecorder,
    ILayeredService<IWebViewResultUrlResponseConverter> webViewResultsLayeredService,
    IBlockCacheAppService blockCacheAppService) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestRequestWebView, MyTelegram.Schema.IWebViewResult>
{
    protected override async Task<MyTelegram.Schema.IWebViewResult> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestRequestWebView obj)
    {
        WebAppInitDataBuilder.ValidateThemeParamsOrThrow(obj.ThemeParams);

        var botReadModel = await botWriteAccessService.ResolveValidBotAsync(input, obj.Bot);

        if (await blockCacheAppService.IsBlockedAsync(input.UserId, botReadModel.UserId))
        {
            RpcErrors.RpcErrors400.YouBlockedUser.ThrowRpcError();
        }

        await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerType == PeerType.Empty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        // from_bot_menu and an explicit url are only meaningful in the chat with the bot itself.
        if ((obj.FromBotMenu || !string.IsNullOrEmpty(obj.Url)) &&
            !(peer!.PeerType == PeerType.User && peer.PeerId == botReadModel.UserId))
        {
            RpcErrors.RpcErrors400.BotWebviewDisabled.ThrowRpcError();
        }

        if (!string.IsNullOrEmpty(obj.Url) && !IsValidWebViewUrl(obj.Url))
        {
            RpcErrors.RpcErrors400.UrlInvalid.ThrowRpcError();
        }

        Peer? sendAs = null;
        if (obj.SendAs != null)
        {
            await accessHashHelper.CheckAccessHashAsync(input, obj.SendAs);
            sendAs = peerHelper.GetPeer(obj.SendAs, input.UserId);
        }

        var baseUrl = await webViewSessionStore.ResolveBotUrlAsync(botReadModel.UserId, obj.Url);
        if (baseUrl == null)
        {
            RpcErrors.RpcErrors400.BotWebviewDisabled.ThrowRpcError();
        }

        var queryId = await webViewSessionStore.CreateSessionAsync(
            botReadModel.UserId,
            input.UserId,
            peer!,
            baseUrl!,
            obj.Silent,
            obj.ReplyTo,
            sendAs);

        var user = await userAppService.GetAsync(input.UserId);
        var (botToken, sameOrigin) = await webViewSessionStore.GetLaunchSettingsAsync(botReadModel.UserId);
        var channel = peer!.PeerType == PeerType.Channel ? await channelAppService.GetAsync((long?)peer.PeerId) : null;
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
                queryId: queryId,
                chatType: chatType,
                chatInstance: chatInstance,
                startParam: obj.StartParam,
                allowsWriteToPm: allowsWrite);
            signedUrl = WebAppInitDataBuilder.AppendInitDataFragment(baseUrl!, initData);
        }

        // Opening a mini app is what topPeerCategoryBotsApp ranks; nothing else records it.
        // See https://corefork.telegram.org/api/top-rating
        await topPeerUsageRecorder.RecordAsync(input.UserId, TopPeerCategory.BotsApp, PeerType.User,
            botReadModel.UserId);

        var result = new TWebViewResultUrl
        {
            QueryId = queryId,
            Url = signedUrl,
            SameOrigin = sameOrigin,
            Fullsize = !obj.Compact && !obj.Fullscreen,
            Fullscreen = obj.Fullscreen
        };

        return webViewResultsLayeredService.GetConverter(input.Layer).ToLayeredData(result);
    }

    private static bool IsValidWebViewUrl(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
    }
}
