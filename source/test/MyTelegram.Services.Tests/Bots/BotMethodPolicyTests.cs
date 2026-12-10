using MyTelegram.Schema;
using MyTelegram.Services.Services;

namespace MyTelegram.Services.Tests.Bots;

public class BotMethodPolicyTests
{
    private const long BotId = MyTelegramConsts.BotUserInitId + 5;
    private const long UserId = 2010001;
    private const long AnonymousUserId = 0;

    private static readonly Type[] AllSchemaRequestTypes = typeof(RequestInvokeWithLayer).Assembly
        .GetTypes()
        .Where(t => t is { IsClass: true, IsAbstract: false } &&
                    t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRequest<>)))
        .OrderBy(t => t.FullName, StringComparer.Ordinal)
        .ToArray();

    public static TheoryData<IObject> UserOnlyMethods() => new()
    {
        new MyTelegram.Schema.Messages.RequestGetHistory(),
        new MyTelegram.Schema.Messages.LayerN.RequestGetHistory(),
        new MyTelegram.Schema.Messages.RequestGetDialogs(),
        new MyTelegram.Schema.Messages.RequestSearch(),
        new MyTelegram.Schema.Channels.RequestInviteToChannel(),
        new MyTelegram.Schema.Channels.RequestToggleSlowMode(),
        new MyTelegram.Schema.Channels.RequestGetAdminLog(),
        new MyTelegram.Schema.Channels.RequestDeleteParticipantHistory(),
        new MyTelegram.Schema.Channels.RequestToggleAntiSpam(),
        new MyTelegram.Schema.Channels.RequestToggleSignatures(),
        new MyTelegram.Schema.Messages.RequestToggleNoForwards(),
        new MyTelegram.Schema.Messages.LayerN.RequestToggleNoForwards(),
        new MyTelegram.Schema.Messages.RequestGetPeerSettings(),
        new MyTelegram.Schema.Messages.RequestHidePeerSettingsBar(),
        new MyTelegram.Schema.Messages.RequestReportSpam(),
        new MyTelegram.Schema.Account.RequestReportPeer(),
        new MyTelegram.Schema.Contacts.RequestAcceptContact(),
        new MyTelegram.Schema.Contacts.RequestAddContact(),
        new MyTelegram.Schema.Contacts.RequestBlock(),
        new MyTelegram.Schema.Contacts.RequestUnblock(),
        new MyTelegram.Schema.Account.RequestToggleConnectedBotPaused(),
        new MyTelegram.Schema.Account.RequestDisablePeerConnectedBot(),
        new MyTelegram.Schema.Account.RequestToggleNoPaidMessagesException(),
        new MyTelegram.Schema.Contacts.RequestGetLocated(),
        new MyTelegram.Schema.Channels.RequestEditLocation(),
        new MyTelegram.Schema.Messages.RequestGetSponsoredMessages(),
        new MyTelegram.Schema.Messages.RequestViewSponsoredMessage(),
        new MyTelegram.Schema.Messages.RequestClickSponsoredMessage(),
        new MyTelegram.Schema.Messages.RequestReportSponsoredMessage(),
        new MyTelegram.Schema.Account.RequestToggleSponsoredMessages(),
        new MyTelegram.Schema.Contacts.RequestGetSponsoredPeers(),
        new MyTelegram.Schema.Channels.RequestRestrictSponsoredMessages(),
        new MyTelegram.Schema.Channels.RequestSetBoostsToUnblockRestrictions(),
        new MyTelegram.Schema.Channels.RequestSetEmojiStickers(),
        // Web Events / Mini Apps / OAuth user-only methods
        new MyTelegram.Schema.Messages.RequestRequestWebView(),
        new MyTelegram.Schema.Messages.RequestRequestSimpleWebView(),
        new MyTelegram.Schema.Messages.RequestRequestAppWebView(),
        new MyTelegram.Schema.Messages.RequestRequestMainWebView(),
        new MyTelegram.Schema.Messages.RequestProlongWebView(),
        new MyTelegram.Schema.Messages.RequestSendWebViewData(),
        new MyTelegram.Schema.Messages.RequestGetBotApp(),
        new MyTelegram.Schema.Messages.RequestGetAttachMenuBots(),
        new MyTelegram.Schema.Messages.RequestGetAttachMenuBot(),
        new MyTelegram.Schema.Messages.RequestToggleBotInAttachMenu(),
        new MyTelegram.Schema.Messages.RequestGetPreparedInlineMessage(),
        new MyTelegram.Schema.Messages.RequestSendInlineBotResult(),
        new MyTelegram.Schema.Messages.RequestSendBotRequestedPeer(),
        new MyTelegram.Schema.Messages.RequestRequestUrlAuth(),
        new MyTelegram.Schema.Messages.RequestAcceptUrlAuth(),
        new MyTelegram.Schema.Messages.RequestDeclineUrlAuth(),
        new MyTelegram.Schema.Messages.RequestCheckUrlAuthMatchCode(),
        new MyTelegram.Schema.Bots.RequestCanSendMessage(),
        new MyTelegram.Schema.Bots.RequestAllowSendMessage(),
        new MyTelegram.Schema.Bots.RequestInvokeWebViewCustomMethod(),
        new MyTelegram.Schema.Bots.RequestCheckDownloadFileParams(),
        new MyTelegram.Schema.Bots.RequestToggleUserEmojiStatusPermission(),
        new MyTelegram.Schema.Bots.RequestGetRequestedWebViewButton(),
        new MyTelegram.Schema.Bots.RequestCreateBot(),
        // Layer 225-237 user-only methods (SIM bind, Firebase PNV, AI compose, Communities, Feed, Onramp, TON Wallet, etc.)
        new MyTelegram.Schema.Account.RequestRequestSimBind(),
        new MyTelegram.Schema.Account.RequestConfirmSimBind(),
        new MyTelegram.Schema.Account.RequestRequestSimBindOutbound(),
        new MyTelegram.Schema.Account.RequestConfirmSimBindOutbound(),
        new MyTelegram.Schema.Account.RequestGetSimBindState(),
        new MyTelegram.Schema.Account.RequestReportSimState(),
        new MyTelegram.Schema.Account.RequestReportSimBindDiagnostics(),
        new MyTelegram.Schema.Account.RequestConfirmBotConnection(),
        new MyTelegram.Schema.Account.RequestGetWebBrowserSettings(),
        new MyTelegram.Schema.Account.RequestUpdateWebBrowserSettings(),
        new MyTelegram.Schema.Account.RequestToggleWebBrowserSettingsException(),
        new MyTelegram.Schema.Account.RequestDeleteWebBrowserSettingsExceptions(),
        new MyTelegram.Schema.AiCompose.RequestSetChatStyle(),
        new MyTelegram.Schema.Auth.RequestCancelWebTokenAuthorization(),
        new MyTelegram.Schema.Auth.RequestInitFirebasePnvLogin(),
        new MyTelegram.Schema.Auth.RequestFinishFirebasePnvLogin(),
        new MyTelegram.Schema.Auth.RequestFirebasePnvSignUp(),
        new MyTelegram.Schema.Auth.RequestSendCode(),
        new MyTelegram.Schema.Auth.LayerN.RequestSendCode(),
        new MyTelegram.Schema.Auth.RequestSignIn(),
        new MyTelegram.Schema.Auth.RequestSignUp(),
        new MyTelegram.Schema.Auth.LayerN.RequestSignUp(),
        new MyTelegram.Schema.Bots.RequestAddUsername(),
        new MyTelegram.Schema.Bots.RequestRemoveUsername(),
        new MyTelegram.Schema.Bots.RequestCheckUsername(),
        new MyTelegram.Schema.Bots.RequestGetProfileWidgetPublicData(),
        new MyTelegram.Schema.Bots.RequestGetProfileWidgetQueryAnswer(),
        new MyTelegram.Schema.Channels.RequestEditChannelNews(),
        new MyTelegram.Schema.Channels.RequestJoinChannel(),
        new MyTelegram.Schema.Channels.RequestCreateChannel(),
        new MyTelegram.Schema.Channels.RequestDeleteChannel(),
        new MyTelegram.Schema.Channels.RequestReadHistory(),
        new MyTelegram.Schema.Channels.LayerN.RequestExportMessageLink(),
        new MyTelegram.Schema.Communities.RequestCreate(),
        new MyTelegram.Schema.Communities.RequestGetJoinedCommunities(),
        new MyTelegram.Schema.Communities.RequestTogglePeerLink(),
        new MyTelegram.Schema.Contacts.RequestExportNoPaidMessagesToken(),
        new MyTelegram.Schema.Contacts.RequestImportNoPaidMessagesToken(),
        new MyTelegram.Schema.Ephemeral.RequestGetWelcomeMessages(),
        new MyTelegram.Schema.Ephemeral.RequestDeleteWelcomeMessage(),
        new MyTelegram.Schema.Ephemeral.RequestDeleteAllWelcomeMessages(),
        new MyTelegram.Schema.Ephemeral.RequestGetCallbackAnswer(),
        new MyTelegram.Schema.Ephemeral.RequestReportMessage(),
        new MyTelegram.Schema.Feed.RequestGetFeed(),
        new MyTelegram.Schema.Feed.RequestGetForYou(),
        new MyTelegram.Schema.Feed.RequestGetSettings(),
        new MyTelegram.Schema.Feed.RequestSetSelectedTab(),
        new MyTelegram.Schema.Feed.RequestSetExpandedView(),
        new MyTelegram.Schema.Feed.RequestSetForYouSettings(),
        new MyTelegram.Schema.Feed.RequestTranslatePosts(),
        new MyTelegram.Schema.Feed.RequestGetHiddenChannels(),
        new MyTelegram.Schema.Feed.RequestSetChannelHidden(),
        new MyTelegram.Schema.Help.RequestGetAppConfig(),
        new MyTelegram.Schema.Help.RequestGetNearestDc(),
        new MyTelegram.Schema.Help.RequestGetCountriesList(),
        new MyTelegram.Schema.Help.RequestGetTimezonesList(),
        new MyTelegram.Schema.Langpack.RequestGetLangPack(),
        new MyTelegram.Schema.Langpack.LayerN.RequestGetLangPack(),
        new MyTelegram.Schema.Messages.RequestComposeRichMessageWithAI(),
        new MyTelegram.Schema.Messages.RequestTranslateRichMessage(),
        new MyTelegram.Schema.Messages.RequestSetShareTheme(),
        new MyTelegram.Schema.Messages.RequestGetBotWidgetQueryAnswer(),
        new MyTelegram.Schema.Messages.RequestGetWidgetPublicData(),
        new MyTelegram.Schema.Messages.RequestInviteUsersToBot(),
        new MyTelegram.Schema.Messages.RequestRequestChatJoinWebView(),
        new MyTelegram.Schema.Messages.RequestReportFeedEvents(),
        new MyTelegram.Schema.Messages.RequestReportNotSpam(),
        new MyTelegram.Schema.Messages.RequestTranscribeAudioFile(),
        new MyTelegram.Schema.Messages.RequestGetTranscriptionLangs(),
        new MyTelegram.Schema.Messages.RequestGetTranscriptionModels(),
        new MyTelegram.Schema.Messages.RequestGetVoipModels(),
        new MyTelegram.Schema.Messages.RequestReadHistory(),
        new MyTelegram.Schema.Payments.RequestGetStarsStatus(),
        new MyTelegram.Schema.Payments.RequestGetStarsTransactionsByID(),
        new MyTelegram.Schema.Payments.RequestDeleteStarGift(),
        new MyTelegram.Schema.Payments.RequestConvertStarGift(),
        new MyTelegram.Schema.Payments.RequestTransferStarGift(),
        new MyTelegram.Schema.Payments.RequestUpgradeStarGift(),
        new MyTelegram.Schema.Payments.RequestResolveStarGiftOffer(),
        new MyTelegram.Schema.Payments.RequestCreateOnrampSession(),
        new MyTelegram.Schema.Payments.RequestGetOnrampLimits(),
        new MyTelegram.Schema.Payments.RequestGetOnrampQuote(),
        new MyTelegram.Schema.Payments.RequestGetCurrencyRates(),
        new MyTelegram.Schema.Payments.RequestBuyStarGiftOnchain(),
        new MyTelegram.Schema.Payments.RequestWithdrawStarsRevenueToWallet(),
        new MyTelegram.Schema.Photos.RequestDeletePhotos(),
        new MyTelegram.Schema.Photos.RequestUploadContactProfilePhoto(),
        new MyTelegram.Schema.Phone.RequestRequestCall(),
        new MyTelegram.Schema.Stickers.RequestCheckShortName(),
        new MyTelegram.Schema.Stickers.RequestSuggestShortName(),
        new MyTelegram.Schema.Stories.RequestDeleteStories(),
        new MyTelegram.Schema.Stories.RequestCanSendStory(),
        new MyTelegram.Schema.Stories.RequestActivateStealthMode(),
        new MyTelegram.Schema.Toncenter.RequestGetStreamingUrl(),
        new MyTelegram.Schema.Toncenter.RequestPerformApiRequest(),
        new MyTelegram.Schema.Upload.RequestGetCdnFile(),
        new MyTelegram.Schema.Upload.RequestGetWebFile(),
        new MyTelegram.Schema.Wallet.RequestGetState(),
        new MyTelegram.Schema.Wallet.RequestSendTransfer(),
        new MyTelegram.Schema.Wallet.RequestGetNfts(),
        new MyTelegram.Schema.Wallet.RequestTonConnectCreateSession(),
        new MyTelegram.Schema.Wallet.RequestTonConnectGetPending(),
        new MyTelegram.Schema.Wallet.RequestTonConnectGetSessions(),
        new MyTelegram.Schema.Wallet.RequestTonConnectRegisterKey()
    };

    [Theory]
    [MemberData(nameof(UserOnlyMethods))]
    public void UserOnlyMethods_AreRefusedToBots_ButNotToUsersOrAnonymous(IObject request)
    {
        BotMethodPolicy.IsForbiddenForBot(BotId, request).ShouldBeTrue(request.GetType().FullName);
        BotMethodPolicy.IsForbiddenForBot(UserId, request).ShouldBeFalse(request.GetType().FullName);
        BotMethodPolicy.IsForbiddenForBot(AnonymousUserId, request).ShouldBeFalse(request.GetType().FullName);
    }

    [Fact]
    public void AWrappedRequest_IsJudgedByItsInnermostQuery()
    {
        var wrapped = new RequestInvokeWithLayer
        {
            Layer = 237,
            Query = new RequestInvokeWithoutUpdates { Query = new MyTelegram.Schema.Messages.RequestGetDialogs() }
        };

        BotMethodPolicy.IsForbiddenForBot(BotId, wrapped).ShouldBeTrue();

        var wrappedAllowed = new RequestInvokeWithLayer
        {
            Layer = 237,
            Query = new RequestInvokeWithoutUpdates { Query = new MyTelegram.Schema.Messages.RequestSendMessage() }
        };

        BotMethodPolicy.IsForbiddenForBot(BotId, wrappedAllowed).ShouldBeFalse();

        var wrappedNull = new RequestInvokeWithTakeout
        {
            TakeoutId = 1,
            Query = null!
        };

        BotMethodPolicy.IsForbiddenForBot(BotId, wrappedNull).ShouldBeFalse();
    }

    [Fact]
    public void BusinessConnectionWrapper_AllowsUserOnlyBusinessMethods_WhileDirectCallsStayForbidden()
    {
        IObject[] businessWrappedUserOnlyMethods =
        [
            new MyTelegram.Schema.Account.RequestUpdateProfile(),
            new MyTelegram.Schema.Account.RequestUpdateUsername(),
            new MyTelegram.Schema.Account.RequestSetGlobalPrivacySettings(),
            new MyTelegram.Schema.Messages.RequestReadHistory(),
            new MyTelegram.Schema.Payments.RequestGetStarsStatus(),
            new MyTelegram.Schema.Payments.RequestConvertStarGift(),
            new MyTelegram.Schema.Payments.RequestDeleteStarGift(),
            new MyTelegram.Schema.Payments.RequestTransferStarGift(),
            new MyTelegram.Schema.Payments.RequestUpgradeStarGift(),
            new MyTelegram.Schema.Stories.RequestDeleteStories(),
            new MyTelegram.Schema.Photos.RequestDeletePhotos()
        ];

        foreach (var inner in businessWrappedUserOnlyMethods)
        {
            BotMethodPolicy.IsForbiddenForBot(BotId, inner).ShouldBeTrue(inner.GetType().FullName);

            var viaBusiness = new RequestInvokeWithBusinessConnection
            {
                ConnectionId = "conn-1",
                Query = inner
            };
            BotMethodPolicy.IsForbiddenForBot(BotId, viaBusiness).ShouldBeFalse(inner.GetType().FullName);

            var doubleWrapped = new RequestInvokeWithLayer
            {
                Layer = 237,
                Query = viaBusiness
            };
            BotMethodPolicy.IsForbiddenForBot(BotId, doubleWrapped).ShouldBeFalse(inner.GetType().FullName);
        }
    }

    [Fact]
    public void OrdinaryAndNewLayer237BotMethods_AreAllowed()
    {
        IObject[] allowed =
        [
            // Core & Bot-only
            new MyTelegram.Schema.Messages.RequestSendMessage(),
            new MyTelegram.Schema.Channels.RequestEditBanned(),
            new MyTelegram.Schema.Messages.RequestSendWebViewResultMessage(),
            new MyTelegram.Schema.Messages.RequestSavePreparedInlineMessage(),
            new MyTelegram.Schema.Bots.RequestUpdateUserEmojiStatus(),
            new MyTelegram.Schema.Bots.RequestRequestWebViewButton(),
            new MyTelegram.Schema.Contacts.RequestResolveUsername(),
            new MyTelegram.Schema.Messages.RequestSendReaction(),
            new MyTelegram.Schema.Stories.RequestSendStory(),
            new MyTelegram.Schema.Stories.RequestEditStory(),
            new MyTelegram.Schema.Upload.RequestGetFile(),
            new MyTelegram.Schema.Help.RequestGetConfig(),
            new MyTelegram.Schema.Help.RequestGetCdnConfig(),
            new MyTelegram.Schema.Help.RequestSetBotUpdatesStatus(),
            new MyTelegram.Schema.Auth.RequestImportBotAuthorization(),
            new MyTelegram.Schema.Auth.RequestLogOut(),
            new MyTelegram.Schema.Auth.RequestExportAuthorization(),
            new MyTelegram.Schema.Auth.RequestImportAuthorization(),
            new MyTelegram.Schema.Auth.RequestBindTempAuthKey(),
            new MyTelegram.Schema.Auth.RequestDropTempAuthKeys(),
            new MyTelegram.Schema.Photos.RequestUploadProfilePhoto(),
            new MyTelegram.Schema.Photos.RequestUpdateProfilePhoto(),
            new MyTelegram.Schema.Users.RequestGetSavedMusic(),
            // corefork L227 false-positive overrides verified against TDLib + telegram-bot-api
            new MyTelegram.Schema.Payments.RequestBotCancelStarsSubscription(),
            new MyTelegram.Schema.Payments.RequestGetUniqueStarGift(),
            // Layer 225-237 bot-capable methods (managed bots, guest mode, widgets, ephemeral, backdrops)
            new MyTelegram.Schema.Bots.RequestExportBotToken(),
            new MyTelegram.Schema.Bots.RequestGetAccessSettings(),
            new MyTelegram.Schema.Bots.RequestEditAccessSettings(),
            new MyTelegram.Schema.Bots.RequestSetBotSettings(),
            new MyTelegram.Schema.Bots.RequestSetJoinChatResults(),
            new MyTelegram.Schema.Bots.RequestEditProfileWidgetData(),
            new MyTelegram.Schema.Bots.RequestEditProfileWidgetChatData(),
            new MyTelegram.Schema.Messages.RequestGetPersonalChannelHistory(),
            new MyTelegram.Schema.Messages.RequestSetBotGuestChatResult(),
            new MyTelegram.Schema.Messages.RequestGetShareThemeBackdrops(),
            new MyTelegram.Schema.Messages.RequestEditWidgetData(),
            new MyTelegram.Schema.Messages.RequestEditMessageWidgetData(),
            new MyTelegram.Schema.Messages.RequestEditInlineBotMessageWidgetData(),
            new MyTelegram.Schema.Messages.RequestSetBotWidgetQueryAnswer(),
            new MyTelegram.Schema.Ephemeral.RequestSendMessage(),
            new MyTelegram.Schema.Ephemeral.RequestEditMessage(),
            new MyTelegram.Schema.Ephemeral.RequestDeleteMessage()
        ];

        foreach (var req in allowed)
        {
            BotMethodPolicy.IsForbiddenForBot(BotId, req).ShouldBeFalse(req.GetType().FullName);
        }
    }

    [Fact]
    public void ExhaustiveSchemaAudit_AccountsForAll955RequestTypesInLayer237()
    {
        // Guardrail: fail loudly if a future schema layer adds or removes IRequest<T> types
        // without explicitly classifying them for bot accounts.
        AllSchemaRequestTypes.Length.ShouldBe(955);

        var schemaSet = AllSchemaRequestTypes.ToHashSet();
        foreach (var allowedType in BotMethodPolicy.AllowedRequestTypes)
        {
            schemaSet.ShouldContain(allowedType, $"{allowedType.FullName} is not a concrete IRequest<T> in MyTelegram.Schema");
        }

        var allowedCount = 0;
        var forbiddenCount = 0;
        foreach (var requestType in AllSchemaRequestTypes)
        {
            var instance = (IObject)Activator.CreateInstance(requestType)!;
            var forbidden = BotMethodPolicy.IsForbiddenForBot(BotId, instance);
            if (forbidden)
            {
                forbiddenCount++;
            }
            else
            {
                allowedCount++;
            }

            // Regular users and anonymous callers are never blocked by BotMethodPolicy.
            BotMethodPolicy.IsForbiddenForBot(UserId, instance).ShouldBeFalse(requestType.FullName);
            BotMethodPolicy.IsForbiddenForBot(AnonymousUserId, instance).ShouldBeFalse(requestType.FullName);
        }

        allowedCount.ShouldBe(172);
        forbiddenCount.ShouldBe(783);
    }

    [Fact]
    public void PureUserOnlyNamespaces_AreCompletelyForbiddenForBots()
    {
        string[] fullyUserOnlyNamespaces =
        [
            "MyTelegram.Schema.Account.LayerN",
            "MyTelegram.Schema.AiCompose",
            "MyTelegram.Schema.Auth.LayerN",
            "MyTelegram.Schema.Chatlists",
            "MyTelegram.Schema.Communities",
            "MyTelegram.Schema.Contacts.LayerN",
            "MyTelegram.Schema.Feed",
            "MyTelegram.Schema.Folders",
            "MyTelegram.Schema.Fragment",
            "MyTelegram.Schema.Langpack",
            "MyTelegram.Schema.Langpack.LayerN",
            "MyTelegram.Schema.Phone",
            "MyTelegram.Schema.Smsjobs",
            "MyTelegram.Schema.Stats",
            "MyTelegram.Schema.Toncenter",
            "MyTelegram.Schema.Wallet"
        ];

        foreach (var ns in fullyUserOnlyNamespaces)
        {
            var types = AllSchemaRequestTypes.Where(t => t.Namespace == ns).ToArray();
            types.Length.ShouldBeGreaterThan(0, $"Namespace {ns} should contain at least one IRequest<T> type");

            foreach (var t in types)
            {
                var instance = (IObject)Activator.CreateInstance(t)!;
                BotMethodPolicy.IsForbiddenForBot(BotId, instance).ShouldBeTrue(t.FullName);
            }
        }
    }
}
