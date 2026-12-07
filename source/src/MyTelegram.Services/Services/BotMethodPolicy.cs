namespace MyTelegram.Services.Services;

/// <summary>
/// Methods Telegram refuses to bot accounts with <c>BOT_METHOD_INVALID</c>, enforced before any handler
/// runs so each handler need not remember to check.
/// </summary>
/// <remarks>
/// The list is what a real bot was refused on Telegram's servers (Uniclient research notes,
/// <c>research/telegram_notes.md</c>, 2026-04-05): history, dialog and search browsing, and the admin
/// actions only user accounts may perform. Wrapped requests (<c>invokeWithLayer</c> and the like) are
/// judged by their innermost query.
/// </remarks>
public static class BotMethodPolicy
{
    public static bool IsForbiddenForBot(long userId, IObject? request)
    {
        if (userId is < MyTelegramConsts.BotUserInitId or > MyTelegramConsts.ChatIdInitId)
        {
            return false;
        }

        while (request is IHasSubQuery wrapper && request is not RequestInvokeWithBusinessConnection)
        {
            request = wrapper.Query;
        }

        return request is MyTelegram.Schema.Messages.RequestGetHistory
            or MyTelegram.Schema.Messages.LayerN.RequestGetHistory
            or MyTelegram.Schema.Messages.RequestGetDialogs
            or MyTelegram.Schema.Messages.RequestSearch
            or MyTelegram.Schema.Channels.RequestInviteToChannel
            or MyTelegram.Schema.Channels.RequestToggleSlowMode
            or MyTelegram.Schema.Channels.RequestGetAdminLog
            or MyTelegram.Schema.Channels.RequestDeleteParticipantHistory
            or MyTelegram.Schema.Channels.RequestToggleAntiSpam
            or MyTelegram.Schema.Channels.RequestToggleSignatures
            or MyTelegram.Schema.Messages.RequestToggleNoForwards
            or MyTelegram.Schema.Messages.LayerN.RequestToggleNoForwards
            or MyTelegram.Schema.Messages.RequestGetPeerSettings
            or MyTelegram.Schema.Messages.RequestHidePeerSettingsBar
            or MyTelegram.Schema.Messages.RequestReportSpam
            or MyTelegram.Schema.Account.RequestReportPeer
            or MyTelegram.Schema.Contacts.RequestAcceptContact
            or MyTelegram.Schema.Contacts.RequestAddContact
            or MyTelegram.Schema.Contacts.LayerN.RequestAddContact
            or MyTelegram.Schema.Contacts.RequestImportContacts
            or MyTelegram.Schema.Contacts.RequestResolvePhone
            or MyTelegram.Schema.Contacts.RequestGetContacts
            or MyTelegram.Schema.Contacts.RequestGetContactIDs
            or MyTelegram.Schema.Account.RequestInitTakeoutSession
            or MyTelegram.Schema.Account.RequestFinishTakeoutSession
            or MyTelegram.Schema.Messages.RequestGetSplitRanges
            or MyTelegram.Schema.Channels.RequestGetLeftChannels
            or MyTelegram.Schema.Contacts.RequestGetSaved
            or MyTelegram.Schema.Contacts.RequestSearch
            or MyTelegram.Schema.Contacts.LayerN.RequestSearch
            or MyTelegram.Schema.Contacts.RequestDeleteContacts
            or MyTelegram.Schema.Contacts.RequestDeleteByPhones
            or MyTelegram.Schema.Contacts.RequestResetSaved
            or MyTelegram.Schema.Contacts.RequestExportContactToken
            or MyTelegram.Schema.Contacts.RequestImportContactToken
            or MyTelegram.Schema.Contacts.RequestEditCloseFriends
            or MyTelegram.Schema.Contacts.RequestGetBlocked
            or MyTelegram.Schema.Contacts.RequestSetBlocked
            or MyTelegram.Schema.Contacts.RequestBlock
            or MyTelegram.Schema.Contacts.RequestUnblock
            or MyTelegram.Schema.Contacts.RequestBlockFromReplies
            or MyTelegram.Schema.Account.RequestToggleConnectedBotPaused
            or MyTelegram.Schema.Account.RequestDisablePeerConnectedBot
            or MyTelegram.Schema.Account.RequestToggleNoPaidMessagesException
            or MyTelegram.Schema.Contacts.RequestGetLocated
            or MyTelegram.Schema.Channels.RequestEditLocation
            or MyTelegram.Schema.Messages.RequestGetSponsoredMessages
            or MyTelegram.Schema.Messages.RequestViewSponsoredMessage
            or MyTelegram.Schema.Messages.RequestClickSponsoredMessage
            or MyTelegram.Schema.Messages.RequestReportSponsoredMessage
            or MyTelegram.Schema.Account.RequestToggleSponsoredMessages
            or MyTelegram.Schema.Contacts.RequestGetSponsoredPeers
            or MyTelegram.Schema.Channels.RequestRestrictSponsoredMessages
            or MyTelegram.Schema.Channels.RequestSetBoostsToUnblockRestrictions
            or MyTelegram.Schema.Channels.RequestSetEmojiStickers
            or MyTelegram.Schema.Contacts.RequestUpdateContactNote
            or MyTelegram.Schema.Contacts.RequestGetBirthdays
            or MyTelegram.Schema.Users.RequestSuggestBirthday
            or MyTelegram.Schema.Account.RequestUpdateProfile
            or MyTelegram.Schema.Account.RequestUpdateBirthday
            or MyTelegram.Schema.Account.RequestUpdatePersonalChannel
            or MyTelegram.Schema.Account.RequestSetMainProfileTab
            or MyTelegram.Schema.Channels.RequestSetMainProfileTab
            or MyTelegram.Schema.Account.RequestSaveMusic
            or MyTelegram.Schema.Account.RequestGetSavedMusicIds
            or MyTelegram.Schema.Users.RequestGetSavedMusicByID
            or MyTelegram.Schema.Photos.RequestUploadContactProfilePhoto
            or MyTelegram.Schema.Photos.RequestDeletePhotos
            or MyTelegram.Schema.Account.RequestUpdateStatus
            or MyTelegram.Schema.Contacts.RequestGetStatuses
            or MyTelegram.Schema.Account.RequestUpdateColor
            or MyTelegram.Schema.Account.RequestUpdateEmojiStatus
            or MyTelegram.Schema.Account.RequestUpdateUsername
            or MyTelegram.Schema.Account.RequestToggleUsername
            or MyTelegram.Schema.Account.RequestReorderUsernames
            or MyTelegram.Schema.Account.RequestCheckUsername
            or MyTelegram.Schema.Channels.RequestGetAdminedPublicChannels
            or MyTelegram.Schema.Help.RequestDismissSuggestion
            or MyTelegram.Schema.Account.RequestUploadTheme
            or MyTelegram.Schema.Account.RequestCreateTheme
            or MyTelegram.Schema.Account.LayerN.RequestCreateTheme
            or MyTelegram.Schema.Account.RequestUpdateTheme
            or MyTelegram.Schema.Account.RequestSaveTheme
            or MyTelegram.Schema.Account.RequestInstallTheme
            or MyTelegram.Schema.Account.LayerN.RequestInstallTheme
            or MyTelegram.Schema.Account.RequestGetTheme
            or MyTelegram.Schema.Account.LayerN.RequestGetTheme
            or MyTelegram.Schema.Account.RequestGetThemes
            or MyTelegram.Schema.Account.RequestGetChatThemes
            or MyTelegram.Schema.Account.RequestGetUniqueGiftChatThemes
            or MyTelegram.Schema.Messages.RequestSetChatTheme
            or MyTelegram.Schema.Messages.LayerN.RequestSetChatTheme
            or MyTelegram.Schema.Payments.RequestGetStarsRevenueStats
            or MyTelegram.Schema.Payments.RequestGetStarsRevenueWithdrawalUrl
            or MyTelegram.Schema.Payments.RequestGetStarsRevenueAdsAccountUrl
            or MyTelegram.Schema.Account.RequestGetPaidMessagesRevenue
            or MyTelegram.Schema.Bots.RequestCanSendMessage
            or MyTelegram.Schema.Bots.RequestAllowSendMessage
            or MyTelegram.Schema.Bots.RequestInvokeWebViewCustomMethod
            or MyTelegram.Schema.Bots.RequestCheckDownloadFileParams
            or MyTelegram.Schema.Bots.RequestToggleUserEmojiStatusPermission
            or MyTelegram.Schema.Bots.RequestGetRequestedWebViewButton
            or MyTelegram.Schema.Bots.RequestCreateBot
            or MyTelegram.Schema.Messages.RequestRequestWebView
            or MyTelegram.Schema.Messages.RequestRequestSimpleWebView
            or MyTelegram.Schema.Messages.RequestRequestAppWebView
            or MyTelegram.Schema.Messages.RequestRequestMainWebView
            or MyTelegram.Schema.Messages.RequestProlongWebView
            or MyTelegram.Schema.Messages.RequestSendWebViewData
            or MyTelegram.Schema.Messages.RequestGetPreparedInlineMessage
            or MyTelegram.Schema.Messages.RequestSendBotRequestedPeer
            or MyTelegram.Schema.Messages.RequestRequestUrlAuth
            or MyTelegram.Schema.Messages.RequestAcceptUrlAuth
            or MyTelegram.Schema.Messages.RequestDeclineUrlAuth
            or MyTelegram.Schema.Messages.RequestCheckUrlAuthMatchCode
            or MyTelegram.Schema.Messages.RequestToggleBotInAttachMenu
            or MyTelegram.Schema.Messages.RequestGetAttachMenuBots
            or MyTelegram.Schema.Messages.RequestGetAttachMenuBot
            or MyTelegram.Schema.Messages.RequestGetBotApp
            or MyTelegram.Schema.Messages.RequestSendInlineBotResult;
    }
}
