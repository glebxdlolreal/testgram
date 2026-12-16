using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Open a <a href="https://corefork.telegram.org/bots/webapps">bot mini app</a> from a <a href="https://corefork.telegram.org/api/links#direct-mini-app-links">direct Mini App deep link</a>, sending over user information after user confirmation.
/// Possible errors
/// Code Type Description
/// 400 BOT_APP_BOT_INVALID The bot_id passed in the inputBotAppShortName constructor is invalid.
/// 400 BOT_APP_INVALID The specified bot app is invalid.
/// 400 BOT_APP_SHORTNAME_INVALID The specified bot app short name is invalid.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 THEME_PARAMS_INVALID The specified <code>theme_params</code> field is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.requestAppWebView"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class RequestAppWebViewHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IBotAppStore botAppStore,
    IBotWriteAccessService botWriteAccessService,
    IWebViewSessionStore webViewSessionStore,
    ITopPeerUsageRecorder topPeerUsageRecorder,
    IEventBus eventBus,
    ILayeredService<IWebViewResultUrlResponseConverter> webViewResultsLayeredService) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestRequestAppWebView, MyTelegram.Schema.IWebViewResult>
{
    protected override async Task<MyTelegram.Schema.IWebViewResult> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestRequestAppWebView obj)
    {
        WebAppInitDataBuilder.ValidateThemeParamsOrThrow(obj.ThemeParams);

        if (obj.App is TInputBotAppShortName shortNameInput)
        {
            if (string.IsNullOrEmpty(shortNameInput.ShortName))
            {
                RpcErrors.RpcErrors400.BotAppShortnameInvalid.ThrowRpcError();
            }

            long? resolvedBotId = shortNameInput.BotId switch
            {
                TInputUser u => u.UserId,
                TInputUserFromMessage ufm => ufm.UserId,
                _ => null
            };
            if (resolvedBotId == null)
            {
                RpcErrors.RpcErrors400.BotAppBotInvalid.ThrowRpcError();
            }

            if (shortNameInput.BotId is TInputUser inputUser)
            {
                await accessHashHelper.CheckAccessHashAsync(input, inputUser.UserId, inputUser.AccessHash);
            }

            var bot = await userAppService.GetAsync(resolvedBotId);
            if (bot == null || !bot.Bot || bot.IsDeleted == true)
            {
                RpcErrors.RpcErrors400.BotAppBotInvalid.ThrowRpcError();
            }
        }

        var lookup = await botAppStore.ResolveAsync(obj.App, ResolveBotId);
        if (lookup == null)
        {
            RpcErrors.RpcErrors400.BotAppInvalid.ThrowRpcError();
        }

        var botId = lookup!.Value.BotId;
        await botWriteAccessService.CheckAccessAsync(botId, input.UserId);
        var shortName = obj.App is TInputBotAppShortName name
            ? name.ShortName
            : (lookup.Value.Document.TryGetValue("short_name", out var sn) && sn.IsString ? sn.AsString : null);

        await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);

        var baseUrl = await webViewSessionStore.ResolveBotUrlAsync(botId, shortName: shortName);
        if (baseUrl == null)
        {
            RpcErrors.RpcErrors400.BotAppInvalid.ThrowRpcError();
        }

        if (obj.WriteAllowed)
        {
            var alreadyAllowed = await botWriteAccessService.CanSendAsync(input.UserId, botId);
            await botWriteAccessService.GrantAsync(input.UserId, botId);
            if (!alreadyAllowed)
            {
                var botApp = botAppStore.ToBotApp(lookup.Value.Document);
                var action = new TMessageActionBotAllowed { App = botApp };
                await eventBus.PublishAsync(new SendWebViewMessageCommandEvent(
                    input.UserId,
                    input.PermAuthKeyId,
                    input.Layer,
                    new Peer(PeerType.User, botId),
                    string.Empty,
                    Random.Shared.NextInt64(),
                    SendMessageType.MessageService,
                    MessageType.Text,
                    MessageActionBytes: action.ToBytes()));
            }
        }

        var user = await userAppService.GetAsync(input.UserId);
        var (botToken, sameOrigin) = await webViewSessionStore.GetLaunchSettingsAsync(botId);
        var channel = peer.PeerType == PeerType.Channel ? await channelAppService.GetAsync((long?)peer.PeerId) : null;
        var chatType = WebAppInitDataBuilder.ResolveChatType(peer, input.UserId, botId, channel);
        var chatInstance = WebAppInitDataBuilder.ComputeChatInstance(botId, peer, botToken);
        var allowsWrite = obj.WriteAllowed || await botWriteAccessService.CanSendAsync(input.UserId, botId);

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
        }

        await topPeerUsageRecorder.RecordAsync(input.UserId, TopPeerCategory.BotsApp, PeerType.User, botId);

        // Per TDLib WebAppManager.cpp (RequestAppWebViewQuery): query_id MUST be unset (0) here.
        var result = new TWebViewResultUrl
        {
            Url = signedUrl,
            SameOrigin = sameOrigin,
            Fullsize = !obj.Compact && !obj.Fullscreen,
            Fullscreen = obj.Fullscreen
        };

        return webViewResultsLayeredService.GetConverter(input.Layer).ToLayeredData(result);
    }

    private static long? ResolveBotId(IInputUser inputUser)
    {
        return inputUser switch
        {
            TInputUser user => user.UserId,
            TInputUserFromMessage ufm => ufm.UserId,
            _ => null
        };
    }
}
