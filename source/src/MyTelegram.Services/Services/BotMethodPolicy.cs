using System.Collections.Frozen;

namespace MyTelegram.Services.Services;

/// <summary>
/// Enforces Telegram's server-side bot RPC allowlist before any handler runs, refusing all other
/// methods to bot accounts with <c>400 BOT_METHOD_INVALID</c>.
/// </summary>
/// <remarks>
/// Cross-verified against MTProto API Layer 237 (<c>schema.jppgr.am</c>), <c>corefork.telegram.org</c>
/// (Layer 227 <c>errors.json</c> + method docs), <c>tdlib/td</c> (Layer 236), <c>tdlib/telegram-bot-api</c>,
/// and official Telegram clients (tdesktop, Android, iOS, macOS, Web K, Web A, Telegram X, Unigram).
/// Wrapped requests (<c>invokeWithLayer</c>, <c>invokeWithoutUpdates</c>, <c>invokeWithTakeout</c>, etc.)
/// are judged by their innermost query, stopping at <see cref="RequestInvokeWithBusinessConnection"/> so
/// business-supported user-only methods (e.g. <c>account.updateProfile</c>, <c>messages.readHistory</c>,
/// <c>payments.getStarsStatus</c>, <c>stories.deleteStories</c>, <c>payments.deleteStarGift</c>) are
/// validated by <c>InvokeWithBusinessConnectionHandler</c>.
/// </remarks>
public static class BotMethodPolicy
{
    private static readonly FrozenSet<Type> AllowedForBots = new Type[]
    {
        // MTProto transport, service messages & wrappers (MyTelegram.Schema — 27 + 1 LayerN)
        typeof(MyTelegram.Schema.RequestDestroyAuthKey),
        typeof(MyTelegram.Schema.RequestDestroySession),
        typeof(MyTelegram.Schema.RequestGetFutureSalts),
        typeof(MyTelegram.Schema.RequestHttpWait),
        typeof(MyTelegram.Schema.RequestInitConnection),
        typeof(MyTelegram.Schema.RequestInvokeAfterMsg),
        typeof(MyTelegram.Schema.RequestInvokeAfterMsgs),
        typeof(MyTelegram.Schema.RequestInvokeWithApnsSecret),
        typeof(MyTelegram.Schema.RequestInvokeWithBusinessConnection),
        typeof(MyTelegram.Schema.RequestInvokeWithGooglePlayIntegrity),
        typeof(MyTelegram.Schema.RequestInvokeWithLayer),
        typeof(MyTelegram.Schema.RequestInvokeWithMessagesRange),
        typeof(MyTelegram.Schema.RequestInvokeWithReCaptcha),
        typeof(MyTelegram.Schema.RequestInvokeWithTakeout),
        typeof(MyTelegram.Schema.RequestInvokeWithoutUpdates),
        typeof(MyTelegram.Schema.RequestPing),
        typeof(MyTelegram.Schema.RequestPingDelayDisconnect),
        typeof(MyTelegram.Schema.RequestReqDHParams),
        typeof(MyTelegram.Schema.RequestReqPq),
        typeof(MyTelegram.Schema.RequestReqPqMulti),
        typeof(MyTelegram.Schema.RequestRpcDropAnswer),
        typeof(MyTelegram.Schema.RequestSetClientDHParams),
        typeof(MyTelegram.Schema.TGzipPacked),
        typeof(MyTelegram.Schema.TMsgContainer),
        typeof(MyTelegram.Schema.TMsgResendReq),
        typeof(MyTelegram.Schema.TMsgsAck),
        typeof(MyTelegram.Schema.TMsgsStateReq),
        typeof(MyTelegram.Schema.LayerN.RequestInitConnection),

        // Account (1)
        typeof(MyTelegram.Schema.Account.RequestGetBotBusinessConnection),

        // Auth (6)
        typeof(MyTelegram.Schema.Auth.RequestBindTempAuthKey),
        typeof(MyTelegram.Schema.Auth.RequestDropTempAuthKeys),
        typeof(MyTelegram.Schema.Auth.RequestExportAuthorization),
        typeof(MyTelegram.Schema.Auth.RequestImportAuthorization),
        typeof(MyTelegram.Schema.Auth.RequestImportBotAuthorization),
        typeof(MyTelegram.Schema.Auth.RequestLogOut),

        // Bots (21: 17 bot-only + 4 both)
        typeof(MyTelegram.Schema.Bots.RequestAnswerWebhookJSONQuery),
        typeof(MyTelegram.Schema.Bots.RequestEditAccessSettings),
        typeof(MyTelegram.Schema.Bots.RequestEditProfileWidgetChatData),
        typeof(MyTelegram.Schema.Bots.RequestEditProfileWidgetData),
        typeof(MyTelegram.Schema.Bots.RequestExportBotToken),
        typeof(MyTelegram.Schema.Bots.RequestGetAccessSettings),
        typeof(MyTelegram.Schema.Bots.RequestGetBotCommands),
        typeof(MyTelegram.Schema.Bots.RequestGetBotInfo),
        typeof(MyTelegram.Schema.Bots.RequestGetBotMenuButton),
        typeof(MyTelegram.Schema.Bots.RequestRequestWebViewButton),
        typeof(MyTelegram.Schema.Bots.RequestResetBotCommands),
        typeof(MyTelegram.Schema.Bots.RequestSendCustomRequest),
        typeof(MyTelegram.Schema.Bots.RequestSetBotBroadcastDefaultAdminRights),
        typeof(MyTelegram.Schema.Bots.RequestSetBotCommands),
        typeof(MyTelegram.Schema.Bots.RequestSetBotGroupDefaultAdminRights),
        typeof(MyTelegram.Schema.Bots.RequestSetBotInfo),
        typeof(MyTelegram.Schema.Bots.RequestSetBotMenuButton),
        typeof(MyTelegram.Schema.Bots.RequestSetBotSettings),
        typeof(MyTelegram.Schema.Bots.RequestSetCustomVerification),
        typeof(MyTelegram.Schema.Bots.RequestSetJoinChatResults),
        typeof(MyTelegram.Schema.Bots.RequestUpdateUserEmojiStatus),

        // Channels (12 + 2 LayerN)
        typeof(MyTelegram.Schema.Channels.RequestDeleteMessages),
        typeof(MyTelegram.Schema.Channels.RequestEditAdmin),
        typeof(MyTelegram.Schema.Channels.RequestEditBanned),
        typeof(MyTelegram.Schema.Channels.RequestEditPhoto),
        typeof(MyTelegram.Schema.Channels.RequestEditTitle),
        typeof(MyTelegram.Schema.Channels.RequestGetChannels),
        typeof(MyTelegram.Schema.Channels.RequestGetFullChannel),
        typeof(MyTelegram.Schema.Channels.RequestGetMessages),
        typeof(MyTelegram.Schema.Channels.RequestGetParticipant),
        typeof(MyTelegram.Schema.Channels.RequestGetParticipants),
        typeof(MyTelegram.Schema.Channels.RequestLeaveChannel),
        typeof(MyTelegram.Schema.Channels.RequestSetStickers),
        typeof(MyTelegram.Schema.Channels.LayerN.RequestGetMessages),
        typeof(MyTelegram.Schema.Channels.LayerN.RequestGetParticipant),

        // Contacts (1)
        typeof(MyTelegram.Schema.Contacts.RequestResolveUsername),

        // Ephemeral (3: bot ephemeral message send/edit/delete)
        typeof(MyTelegram.Schema.Ephemeral.RequestDeleteMessage),
        typeof(MyTelegram.Schema.Ephemeral.RequestEditMessage),
        typeof(MyTelegram.Schema.Ephemeral.RequestSendMessage),

        // Help (3 + 1 LayerN)
        typeof(MyTelegram.Schema.Help.RequestGetCdnConfig),
        typeof(MyTelegram.Schema.Help.RequestGetConfig),
        typeof(MyTelegram.Schema.Help.RequestSetBotUpdatesStatus),
        typeof(MyTelegram.Schema.Help.LayerN.RequestTest),

        // Messages (51 + 5 LayerN)
        typeof(MyTelegram.Schema.Messages.RequestCreateForumTopic),
        typeof(MyTelegram.Schema.Messages.RequestDeleteChatUser),
        typeof(MyTelegram.Schema.Messages.RequestDeleteMessages),
        typeof(MyTelegram.Schema.Messages.RequestDeleteParticipantReaction),
        typeof(MyTelegram.Schema.Messages.RequestDeleteParticipantReactions),
        typeof(MyTelegram.Schema.Messages.RequestDeleteTopicHistory),
        typeof(MyTelegram.Schema.Messages.RequestEditChatAbout),
        typeof(MyTelegram.Schema.Messages.RequestEditChatDefaultBannedRights),
        typeof(MyTelegram.Schema.Messages.RequestEditChatParticipantRank),
        typeof(MyTelegram.Schema.Messages.RequestEditChatPhoto),
        typeof(MyTelegram.Schema.Messages.RequestEditChatTitle),
        typeof(MyTelegram.Schema.Messages.RequestEditExportedChatInvite),
        typeof(MyTelegram.Schema.Messages.RequestEditForumTopic),
        typeof(MyTelegram.Schema.Messages.RequestEditInlineBotMessage),
        typeof(MyTelegram.Schema.Messages.RequestEditInlineBotMessageWidgetData),
        typeof(MyTelegram.Schema.Messages.RequestEditMessage),
        typeof(MyTelegram.Schema.Messages.RequestEditMessageWidgetData),
        typeof(MyTelegram.Schema.Messages.RequestEditWidgetData),
        typeof(MyTelegram.Schema.Messages.RequestExportChatInvite),
        typeof(MyTelegram.Schema.Messages.RequestForwardMessages),
        typeof(MyTelegram.Schema.Messages.RequestGetChats),
        typeof(MyTelegram.Schema.Messages.RequestGetCustomEmojiDocuments),
        typeof(MyTelegram.Schema.Messages.RequestGetDocumentByHash),
        typeof(MyTelegram.Schema.Messages.RequestGetForumTopicsByID),
        typeof(MyTelegram.Schema.Messages.RequestGetFullChat),
        typeof(MyTelegram.Schema.Messages.RequestGetGameHighScores),
        typeof(MyTelegram.Schema.Messages.RequestGetInlineGameHighScores),
        typeof(MyTelegram.Schema.Messages.RequestGetMessages),
        typeof(MyTelegram.Schema.Messages.RequestGetPersonalChannelHistory),
        typeof(MyTelegram.Schema.Messages.RequestGetShareThemeBackdrops),
        typeof(MyTelegram.Schema.Messages.RequestGetStickerSet),
        typeof(MyTelegram.Schema.Messages.RequestHideChatJoinRequest),
        typeof(MyTelegram.Schema.Messages.RequestSavePreparedInlineMessage),
        typeof(MyTelegram.Schema.Messages.RequestSendMedia),
        typeof(MyTelegram.Schema.Messages.RequestSendMessage),
        typeof(MyTelegram.Schema.Messages.RequestSendMultiMedia),
        typeof(MyTelegram.Schema.Messages.RequestSendReaction),
        typeof(MyTelegram.Schema.Messages.RequestSendWebViewResultMessage),
        typeof(MyTelegram.Schema.Messages.RequestSetBotCallbackAnswer),
        typeof(MyTelegram.Schema.Messages.RequestSetBotGuestChatResult),
        typeof(MyTelegram.Schema.Messages.RequestSetBotPrecheckoutResults),
        typeof(MyTelegram.Schema.Messages.RequestSetBotShippingResults),
        typeof(MyTelegram.Schema.Messages.RequestSetBotWidgetQueryAnswer),
        typeof(MyTelegram.Schema.Messages.RequestSetGameScore),
        typeof(MyTelegram.Schema.Messages.RequestSetInlineBotResults),
        typeof(MyTelegram.Schema.Messages.RequestSetInlineGameScore),
        typeof(MyTelegram.Schema.Messages.RequestSetTyping),
        typeof(MyTelegram.Schema.Messages.RequestToggleSuggestedPostApproval),
        typeof(MyTelegram.Schema.Messages.RequestUnpinAllMessages),
        typeof(MyTelegram.Schema.Messages.RequestUpdatePinnedMessage),
        typeof(MyTelegram.Schema.Messages.RequestUploadMedia),
        typeof(MyTelegram.Schema.Messages.LayerN.RequestForwardMessages),
        typeof(MyTelegram.Schema.Messages.LayerN.RequestGetMessages),
        typeof(MyTelegram.Schema.Messages.LayerN.RequestGetStickerSet),
        typeof(MyTelegram.Schema.Messages.LayerN.RequestUnpinAllMessages),
        typeof(MyTelegram.Schema.Messages.LayerN.RequestUploadMedia),

        // Payments (9: bot-only + both; includes corefork L227 overrides botCancelStarsSubscription & getUniqueStarGift)
        typeof(MyTelegram.Schema.Payments.RequestBotCancelStarsSubscription),
        typeof(MyTelegram.Schema.Payments.RequestExportInvoice),
        typeof(MyTelegram.Schema.Payments.RequestGetPaymentForm),
        typeof(MyTelegram.Schema.Payments.RequestGetSavedStarGifts),
        typeof(MyTelegram.Schema.Payments.RequestGetStarGifts),
        typeof(MyTelegram.Schema.Payments.RequestGetStarsTransactions),
        typeof(MyTelegram.Schema.Payments.RequestGetUniqueStarGift),
        typeof(MyTelegram.Schema.Payments.RequestRefundStarsCharge),
        typeof(MyTelegram.Schema.Payments.RequestSendStarsForm),

        // Photos (3)
        typeof(MyTelegram.Schema.Photos.RequestGetUserPhotos),
        typeof(MyTelegram.Schema.Photos.RequestUpdateProfilePhoto),
        typeof(MyTelegram.Schema.Photos.RequestUploadProfilePhoto),

        // Premium (1)
        typeof(MyTelegram.Schema.Premium.RequestGetUserBoosts),

        // Stickers (9)
        typeof(MyTelegram.Schema.Stickers.RequestAddStickerToSet),
        typeof(MyTelegram.Schema.Stickers.RequestChangeSticker),
        typeof(MyTelegram.Schema.Stickers.RequestChangeStickerPosition),
        typeof(MyTelegram.Schema.Stickers.RequestCreateStickerSet),
        typeof(MyTelegram.Schema.Stickers.RequestDeleteStickerSet),
        typeof(MyTelegram.Schema.Stickers.RequestRemoveStickerFromSet),
        typeof(MyTelegram.Schema.Stickers.RequestRenameStickerSet),
        typeof(MyTelegram.Schema.Stickers.RequestReplaceSticker),
        typeof(MyTelegram.Schema.Stickers.RequestSetStickerSetThumb),

        // Stories (2: direct business-story posting/editing; deleteStories requires invokeWithBusinessConnection)
        typeof(MyTelegram.Schema.Stories.RequestEditStory),
        typeof(MyTelegram.Schema.Stories.RequestSendStory),

        // Updates (3 + 1 LayerN)
        typeof(MyTelegram.Schema.Updates.RequestGetChannelDifference),
        typeof(MyTelegram.Schema.Updates.RequestGetDifference),
        typeof(MyTelegram.Schema.Updates.RequestGetState),
        typeof(MyTelegram.Schema.Updates.LayerN.RequestGetDifference),

        // Upload (6)
        typeof(MyTelegram.Schema.Upload.RequestGetCdnFileHashes),
        typeof(MyTelegram.Schema.Upload.RequestGetFile),
        typeof(MyTelegram.Schema.Upload.RequestGetFileHashes),
        typeof(MyTelegram.Schema.Upload.RequestReuploadCdnFile),
        typeof(MyTelegram.Schema.Upload.RequestSaveBigFilePart),
        typeof(MyTelegram.Schema.Upload.RequestSaveFilePart),

        // Users (4)
        typeof(MyTelegram.Schema.Users.RequestGetFullUser),
        typeof(MyTelegram.Schema.Users.RequestGetSavedMusic),
        typeof(MyTelegram.Schema.Users.RequestGetUsers),
        typeof(MyTelegram.Schema.Users.RequestSetSecureValueErrors),
    }.ToFrozenSet();

    /// <summary>
    /// All TL request types permitted for authenticated bot accounts (direct or unwrapped).
    /// </summary>
    public static IReadOnlySet<Type> AllowedRequestTypes => AllowedForBots;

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

        if (request is null)
        {
            return false;
        }

        return !AllowedForBots.Contains(request.GetType());
    }
}
