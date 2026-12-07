using MyTelegram.Schema;
using MyTelegram.Services.Services;

namespace MyTelegram.Services.Tests.Bots;

public class BotMethodPolicyTests
{
    private const long BotId = MyTelegramConsts.BotUserInitId + 5;
    private const long UserId = 2010001;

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
        new MyTelegram.Schema.Bots.RequestCreateBot()
    };

    [Theory]
    [MemberData(nameof(UserOnlyMethods))]
    public void UserOnlyMethods_AreRefusedToBots_ButNotToUsers(IObject request)
    {
        BotMethodPolicy.IsForbiddenForBot(BotId, request).ShouldBeTrue();
        BotMethodPolicy.IsForbiddenForBot(UserId, request).ShouldBeFalse();
    }

    [Fact]
    public void AWrappedRequest_IsJudgedByItsInnermostQuery()
    {
        var wrapped = new RequestInvokeWithLayer
        {
            Layer = 222,
            Query = new RequestInvokeWithoutUpdates { Query = new MyTelegram.Schema.Messages.RequestGetDialogs() }
        };

        BotMethodPolicy.IsForbiddenForBot(BotId, wrapped).ShouldBeTrue();
    }

    [Fact]
    public void OrdinaryBotMethods_AreAllowed()
    {
        BotMethodPolicy.IsForbiddenForBot(BotId, new MyTelegram.Schema.Messages.RequestSendMessage()).ShouldBeFalse();
        BotMethodPolicy.IsForbiddenForBot(BotId, new MyTelegram.Schema.Channels.RequestEditBanned()).ShouldBeFalse();
        BotMethodPolicy.IsForbiddenForBot(BotId, new MyTelegram.Schema.Messages.RequestSendWebViewResultMessage()).ShouldBeFalse();
        BotMethodPolicy.IsForbiddenForBot(BotId, new MyTelegram.Schema.Messages.RequestSavePreparedInlineMessage()).ShouldBeFalse();
        BotMethodPolicy.IsForbiddenForBot(BotId, new MyTelegram.Schema.Bots.RequestUpdateUserEmojiStatus()).ShouldBeFalse();
        BotMethodPolicy.IsForbiddenForBot(BotId, new MyTelegram.Schema.Bots.RequestRequestWebViewButton()).ShouldBeFalse();
    }
}
