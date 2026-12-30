# Update recovery and push delivery

## Recovery

The global difference merges channel rows and durable events with zero PTS in global sequence order. User PTS, encrypted QTS and bot QTS have separate lookahead. The per-account, per-authorization MongoDB collection `difference_checkpoints` keeps the last global page boundary and its returned state so a retry can replay the last page. This covers a lost last response. Older simultaneous requests on the same authorization can supersede each other. Channel differences leave this cursor alone.

A short-lived public or invite-peek watch in `channel_difference_watches` sends only a refresh signal. The client must fetch the channel difference with its normal access checks. Existing channel membership fan-out stays in session-server.

## Native session-server

The existing `build/docker/session-server/patch-user-only-handlers.py` patch checks the vendor image executable by SHA-256 and changes payment handler routing. The deployed NativeAOT ELF examined for this change had SHA-256 `eabd4464344ca186955c0b1a39b992548973ec60764d2c06994242dd8938b125`. The compiled event names and fields match the repository's integration contracts. Announcing `DeviceRegisteredEvent` alone produced no wake-up in the two-client test.

The gateway observes the dedicated 420-second heartbeat used by [Android](https://github.com/DrKLO/Telegram/blob/master/TMessagesProj/jni/tgnet/ConnectionsManager.cpp) and stores a short-lived Redis route for that transport. Disconnect removes only the matching connection. Query checks the active owner and registered unsigned session identifier. It queues a single `updatesTooLong` through the native response event. Session-server still handles MTProto. A queue acknowledgement cannot confirm that a client received the signal. A disconnected route returns `NoConnection`. No additional binary patch is required.

Enable `App__Push__Enabled` and `App__Push__Internal__Enabled` for type 7. The query server also accepts addressed channel notifications from the native server. Its own `App:EnablePushNotification` setting was off on the inspected deployment. General channel push therefore remains unverified. Restarting the native server loses its in-memory temporary keys.

## Providers

APNs (1 and 9), FCM (2), WNS (8), Web Push (10) and HMS (13) need their provider settings. Type 4 requires `App__Push__SimplePushEnabled` and a public HTTPS subscription endpoint. Types 3, 5, 6, 11 and 12 return `Unsupported`. Provider acceptance, delivery receipts and internal queueing have different meanings. The `MyTelegram.Push` meter exposes `push.outcomes`, `push.skips`, `push.retries` and `push.queue.overflows`. Overflow runs delivery inline. The in-memory work queue does not survive process termination.

## Template inventory

The [Telegram configuration](https://corefork.telegram.org/api/config.json) lists 190 push argument layouts. 186 have a constant in `PushNotificationTypes.g.cs` and 115 have a matching builder branch, including computed group and album keys. The table records expected argument order. A branch alone gives no guarantee that the specific event is routed to an active client.

Message and React refer to `MessagePushDataBuilder`. The reaction event currently routes personal reactions. Story, Secret, Call and Privacy refer to `StoryUpdatesSender`, `SecretChatAppService`, `RequestCallHandler` and `PushNotificationEventHandler`. A dash in the last column means no dedicated branch was found. Service events outside this catalogue include `MESSAGE_DELETED`, `READ_HISTORY`, `STORY_DELETED` and `READ_STORIES`. Authorization cleanup removes registrations. A client-side `SESSION_REVOKE` signal is still outstanding.

| Key | Arguments in order | Constant | Builder |
| --- | --- | --- | --- |
| `AUTH_REGION` | device name, location | AuthRegion | — |
| `AUTH_UNKNOWN` | device name | AuthUnknown | — |
| `CHANNEL_MESSAGES` | message author | ChannelMessages | — |
| `CHANNEL_MESSAGE_AUDIO` | message author | ChannelMessageAudio | Message |
| `CHANNEL_MESSAGE_CONTACT` | message author, contact name | ChannelMessageContact | Message |
| `CHANNEL_MESSAGE_DOC` | message author | ChannelMessageDoc | Message |
| `CHANNEL_MESSAGE_DOCS` | channel name, count | ChannelMessageDocs | Message |
| `CHANNEL_MESSAGE_FWDS` | message author, count | ChannelMessageFwds | — |
| `CHANNEL_MESSAGE_GAME` | message author, game name | ChannelMessageGame | Message |
| `CHANNEL_MESSAGE_GAME_SCORE` | user, game name, score | ChannelMessageGameScore | — |
| `CHANNEL_MESSAGE_GEO` | channel name | ChannelMessageGeo | Message |
| `CHANNEL_MESSAGE_GEOLIVE` | channel name | ChannelMessageGeolive | Message |
| `CHANNEL_MESSAGE_GIF` | channel name | ChannelMessageGif | Message |
| `CHANNEL_MESSAGE_GIVEAWAY` | channel name, premium count, months | ChannelMessageGiveaway | Message |
| `CHANNEL_MESSAGE_GIVEAWAY_STARS` | channel name, count, stars | ChannelMessageGiveawayStars | Message |
| `CHANNEL_MESSAGE_NOTEXT` | channel name | ChannelMessageNotext | Message |
| `CHANNEL_MESSAGE_PAID_MEDIA` | channel name, stars | ChannelMessagePaidMedia | Message |
| `CHANNEL_MESSAGE_PHOTO` | channel name | ChannelMessagePhoto | Message |
| `CHANNEL_MESSAGE_PHOTOS` | channel name, count | ChannelMessagePhotos | Message |
| `CHANNEL_MESSAGE_PLAYLIST` | channel name, count | ChannelMessagePlaylist | Message |
| `CHANNEL_MESSAGE_POLL` | channel name, poll name | ChannelMessagePoll | Message |
| `CHANNEL_MESSAGE_QUIZ` | channel name, quiz name | ChannelMessageQuiz | Message |
| `CHANNEL_MESSAGE_ROUND` | channel name | ChannelMessageRound | Message |
| `CHANNEL_MESSAGE_STICKER` | channel name, sticker emoji | ChannelMessageSticker | Message |
| `CHANNEL_MESSAGE_STORY` | channel name | ChannelMessageStory | — |
| `CHANNEL_MESSAGE_TEXT` | channel name, message body | ChannelMessageText | Message |
| `CHANNEL_MESSAGE_TODO` | channel name, checklist title | ChannelMessageTodo | Message |
| `CHANNEL_MESSAGE_TODO_APPEND` | channel name, count | ChannelMessageTodoAppend | — |
| `CHANNEL_MESSAGE_TODO_DONE` | channel name, count | ChannelMessageTodoDone | — |
| `CHANNEL_MESSAGE_VIDEO` | channel name | ChannelMessageVideo | Message |
| `CHANNEL_MESSAGE_VIDEOS` | channel name, count | ChannelMessageVideos | Message |
| `CHAT_ADD_MEMBER` | message author, chat name, new participant name | ChatAddMember | — |
| `CHAT_ADD_YOU` | user name, group name | ChatAddYou | — |
| `CHAT_CREATED` | message author, chat name | ChatCreated | — |
| `CHAT_DELETE_MEMBER` | message author, chat name, dropped participant name | ChatDeleteMember | — |
| `CHAT_DELETE_YOU` | message author, chat name | ChatDeleteYou | — |
| `CHAT_JOINED` | user name, group name | ChatJoined | — |
| `CHAT_LEFT` | message author, chat name | ChatLeft | — |
| `CHAT_MESSAGES` | user name, group name | ChatMessages | — |
| `CHAT_MESSAGE_AUDIO` | message author, chat name | ChatMessageAudio | Message |
| `CHAT_MESSAGE_CONTACT` | user name, group name, contact name | ChatMessageContact | Message |
| `CHAT_MESSAGE_DOC` | user name, group name | ChatMessageDoc | Message |
| `CHAT_MESSAGE_DOCS` | user name, group name, count | ChatMessageDocs | Message |
| `CHAT_MESSAGE_FWDS` | user name, group name, count | ChatMessageFwds | — |
| `CHAT_MESSAGE_GAME` | user name, group name, game name | ChatMessageGame | Message |
| `CHAT_MESSAGE_GAME_SCORE` | user name, group name, game name, score | ChatMessageGameScore | — |
| `CHAT_MESSAGE_GEO` | message author, chat name | ChatMessageGeo | Message |
| `CHAT_MESSAGE_GEOLIVE` | user name, group name | ChatMessageGeolive | Message |
| `CHAT_MESSAGE_GIF` | user name, group name | ChatMessageGif | Message |
| `CHAT_MESSAGE_GIVEAWAY` | user name, group name, premium count, months | ChatMessageGiveaway | Message |
| `CHAT_MESSAGE_GIVEAWAY_STARS` | user name, group name, count, stars | ChatMessageGiveawayStars | Message |
| `CHAT_MESSAGE_INVOICE` | user name, group name, product name | ChatMessageInvoice | Message |
| `CHAT_MESSAGE_NOTEXT` | message author, chat name | ChatMessageNotext | Message |
| `CHAT_MESSAGE_PAID_MEDIA` | message author, chat name, stars | ChatMessagePaidMedia | Message |
| `CHAT_MESSAGE_PHOTO` | message author, chat name | ChatMessagePhoto | Message |
| `CHAT_MESSAGE_PHOTOS` | user name, group name, count | ChatMessagePhotos | Message |
| `CHAT_MESSAGE_PLAYLIST` | user name, group name, count | ChatMessagePlaylist | Message |
| `CHAT_MESSAGE_POLL` | user name, group name, poll name | ChatMessagePoll | Message |
| `CHAT_MESSAGE_QUIZ` | user name, group name, quiz name | ChatMessageQuiz | Message |
| `CHAT_MESSAGE_ROUND` | user name, group name | ChatMessageRound | Message |
| `CHAT_MESSAGE_STICKER` | user name, group name, sticker emoji | ChatMessageSticker | Message |
| `CHAT_MESSAGE_STORY` | group name | ChatMessageStory | — |
| `CHAT_MESSAGE_TEXT` | message author, chat name, message body | ChatMessageText | Message |
| `CHAT_MESSAGE_TODO` | user, group name, checklist title | ChatMessageTodo | Message |
| `CHAT_MESSAGE_TODO_APPEND` | user, group name, count | ChatMessageTodoAppend | — |
| `CHAT_MESSAGE_TODO_DONE` | user name, group name, count | ChatMessageTodoDone | — |
| `CHAT_MESSAGE_VIDEO` | message author, chat name | ChatMessageVideo | Message |
| `CHAT_MESSAGE_VIDEOS` | user name, group name, count | ChatMessageVideos | Message |
| `CHAT_PHOTO_EDITED` | message author, chat name | ChatPhotoEdited | — |
| `CHAT_REACT_AUDIO` | user name, group name, reaction | ChatReactAudio | React |
| `CHAT_REACT_CONTACT` | user name, group name, reaction, contact name | ChatReactContact | React |
| `CHAT_REACT_DOC` | user name, group name, reaction | ChatReactDoc | React |
| `CHAT_REACT_GAME` | user name, group name, reaction | ChatReactGame | React |
| `CHAT_REACT_GEO` | user name, group name, reaction | ChatReactGeo | React |
| `CHAT_REACT_GEOLIVE` | user name, group name, reaction | ChatReactGeolive | React |
| `CHAT_REACT_GIF` | user name, group name, reaction | ChatReactGif | React |
| `CHAT_REACT_GIVEAWAY` | user name, group name, reaction | ChatReactGiveaway | React |
| `CHAT_REACT_INVOICE` | user name, group name, reaction | ChatReactInvoice | React |
| `CHAT_REACT_NOTEXT` | user name, group name, reaction | ChatReactNotext | React |
| `CHAT_REACT_PAID_MEDIA` | user name, group name, reaction, stars | ChatReactPaidMedia | React |
| `CHAT_REACT_PHOTO` | user name, group name, reaction | ChatReactPhoto | React |
| `CHAT_REACT_POLL` | user name, group name, reaction, poll name | ChatReactPoll | React |
| `CHAT_REACT_QUIZ` | user name, group name, reaction, quiz name | ChatReactQuiz | React |
| `CHAT_REACT_ROUND` | user name, group name, reaction | ChatReactRound | React |
| `CHAT_REACT_STICKER` | user name, group name, reaction, sticker emoji | ChatReactSticker | React |
| `CHAT_REACT_TEXT` | user name, group name, reaction, message body | ChatReactText | React |
| `CHAT_REACT_TODO` | user name, group name, reaction, checklist title | ChatReactTodo | React |
| `CHAT_REACT_VIDEO` | user name, group name, reaction | ChatReactVideo | React |
| `CHAT_REQ_JOINED` | user name, chat name | ChatReqJoined | — |
| `CHAT_RETURNED` | message author, chat name | ChatReturned | — |
| `CHAT_TITLE_EDITED` | user name, group name | ChatTitleEdited | — |
| `CHAT_VOICECHAT_END` | user name, chat name | ChatVoicechatEnd | — |
| `CHAT_VOICECHAT_INVITE` | user name, chat name, invited users | ChatVoicechatInvite | — |
| `CHAT_VOICECHAT_INVITE_YOU` | user name, chat name | ChatVoicechatInviteYou | — |
| `CHAT_VOICECHAT_START` | user name, chat name | ChatVoicechatStart | — |
| `CONF_CALL_MISSED` | user name | ConfCallMissed | — |
| `CONTACT_JOINED` | contact name | ContactJoined | — |
| `DC_UPDATE` | — | DcUpdate | — |
| `ENCRYPTED_MESSAGE` | — | EncryptedMessage | Secret |
| `ENCRYPTION_ACCEPT` | — | EncryptionAccept | Secret |
| `ENCRYPTION_REQUEST` | — | EncryptionRequest | Secret |
| `LOCKED_MESSAGE` | — | LockedMessage | Privacy |
| `MESSAGES` | user name | Messages | — |
| `MESSAGE_AUDIO` | message author | MessageAudio | Message |
| `MESSAGE_CONTACT` | user name, contact name | MessageContact | Message |
| `MESSAGE_DOC` | user name | MessageDoc | Message |
| `MESSAGE_DOCS` | user name, count | MessageDocs | Message |
| `MESSAGE_FWDS` | user name, count | MessageFwds | — |
| `MESSAGE_GAME` | user name, game name | MessageGame | Message |
| `MESSAGE_GAME_SCORE` | user name, game name, score | MessageGameScore | — |
| `MESSAGE_GEO` | message author | MessageGeo | Message |
| `MESSAGE_GEOLIVE` | user name | MessageGeolive | Message |
| `MESSAGE_GIF` | user name | MessageGif | Message |
| `MESSAGE_GIFTCODE` | user name, duration | MessageGiftcode | — |
| `MESSAGE_GIVEAWAY` | user name, premium count, months | MessageGiveaway | Message |
| `MESSAGE_GIVEAWAY_STARS` | user name, count, stars | MessageGiveawayStars | Message |
| `MESSAGE_INVOICE` | user name, product | MessageInvoice | Message |
| `MESSAGE_NOTEXT` | message author | MessageNotext | Message |
| `MESSAGE_PAID_MEDIA` | message author, stars | MessagePaidMedia | Message |
| `MESSAGE_PHOTO` | message author | MessagePhoto | Message |
| `MESSAGE_PHOTOS` | user name, count | MessagePhotos | Message |
| `MESSAGE_PHOTO_SECRET` | user name | MessagePhotoSecret | — |
| `MESSAGE_PLAYLIST` | user name, count | MessagePlaylist | Message |
| `MESSAGE_POLL` | user name, poll name | MessagePoll | Message |
| `MESSAGE_QUIZ` | user name, quiz name | MessageQuiz | Message |
| `MESSAGE_RECURRING_PAY` | payee, amount | MessageRecurringPay | — |
| `MESSAGE_ROUND` | user name | MessageRound | Message |
| `MESSAGE_SAME_WALLPAPER` | user name | MessageSameWallpaper | — |
| `MESSAGE_SCREENSHOT` | user name | MessageScreenshot | — |
| `MESSAGE_STARGIFT` | user name, stars | MessageStargift | — |
| `MESSAGE_STARGIFT_UNPACK_UPGRADE` | user name | — | — |
| `MESSAGE_STARGIFT_UPGRADE` | user name | MessageStargiftUpgrade | — |
| `MESSAGE_STICKER` | user name, sticker emoji | MessageSticker | Message |
| `MESSAGE_STORY` | user name | MessageStory | — |
| `MESSAGE_STORY_MENTION` | user name | MessageStoryMention | — |
| `MESSAGE_SUGGEST_BIRTHDAY` | user name | — | — |
| `MESSAGE_TEXT` | message author, message body | MessageText | Message |
| `MESSAGE_TODO` | user name, checklist title | MessageTodo | Message |
| `MESSAGE_UNIQUE_STARGIFT` | user name | MessageUniqueStargift | — |
| `MESSAGE_VIDEO` | message author | MessageVideo | Message |
| `MESSAGE_VIDEOS` | user name, count | MessageVideos | Message |
| `MESSAGE_VIDEO_SECRET` | user name | MessageVideoSecret | — |
| `MESSAGE_WALLPAPER` | user name | MessageWallpaper | — |
| `OAUTH_REQUEST` | domain, region | — | — |
| `PHONE_CALL_MISSED` | user name | PhoneCallMissed | — |
| `PHONE_CALL_REQUEST` | user name | PhoneCallRequest | Call |
| `PINNED_AUDIO` | user name | PinnedAudio | — |
| `PINNED_CONTACT` | user name, contact name | PinnedContact | — |
| `PINNED_DOC` | user name | PinnedDoc | — |
| `PINNED_GAME` | user name | PinnedGame | — |
| `PINNED_GAME_SCORE` | user name | PinnedGameScore | — |
| `PINNED_GEO` | user name | PinnedGeo | — |
| `PINNED_GEOLIVE` | user name | PinnedGeolive | — |
| `PINNED_GIF` | user name | PinnedGif | — |
| `PINNED_GIVEAWAY` | user name | PinnedGiveaway | — |
| `PINNED_INVOICE` | user name | PinnedInvoice | — |
| `PINNED_NOTEXT` | user name | PinnedNotext | — |
| `PINNED_PAID_MEDIA` | user name, stars | PinnedPaidMedia | — |
| `PINNED_PHOTO` | user name | PinnedPhoto | — |
| `PINNED_POLL` | user name, poll name | PinnedPoll | — |
| `PINNED_QUIZ` | user name, quiz name | PinnedQuiz | — |
| `PINNED_ROUND` | user name | PinnedRound | — |
| `PINNED_STICKER` | user name, sticker emoji | PinnedSticker | — |
| `PINNED_TEXT` | user name, message body | PinnedText | — |
| `PINNED_TODO` | user name, checklist title | PinnedTodo | — |
| `PINNED_VIDEO` | user name | PinnedVideo | — |
| `REACT_AUDIO` | user name, reaction | ReactAudio | React |
| `REACT_CONTACT` | user name, reaction, contact name | ReactContact | React |
| `REACT_DOC` | user name, reaction | ReactDoc | React |
| `REACT_GAME` | user name, reaction | ReactGame | React |
| `REACT_GEO` | user name, reaction | ReactGeo | React |
| `REACT_GEOLIVE` | user name, reaction | ReactGeolive | React |
| `REACT_GIF` | user name, reaction | ReactGif | React |
| `REACT_GIVEAWAY` | user name, reaction | ReactGiveaway | React |
| `REACT_HIDDEN` | — | ReactHidden | — |
| `REACT_INVOICE` | user name, reaction | ReactInvoice | React |
| `REACT_NOTEXT` | user name, reaction | ReactNotext | React |
| `REACT_PHOTO` | user name, reaction | ReactPhoto | React |
| `REACT_POLL` | user name, reaction, poll name | ReactPoll | React |
| `REACT_QUIZ` | user name, reaction, quiz name | ReactQuiz | React |
| `REACT_ROUND` | user name, reaction | ReactRound | React |
| `REACT_STICKER` | user name, reaction, sticker emoji | ReactSticker | React |
| `REACT_STORY` | peer where the story was posted, reaction | ReactStory | — |
| `REACT_STORY_HIDDEN` | — | ReactStoryHidden | — |
| `REACT_TEXT` | user name, reaction, message body | ReactText | React |
| `REACT_TODO` | user name, reaction, checklist title | ReactTodo | React |
| `REACT_VIDEO` | user name, reaction | ReactVideo | React |
| `STORY_HIDDEN_AUTHOR` | — | StoryHiddenAuthor | Privacy |
| `STORY_LIVE` | — | — | — |
| `STORY_NOTEXT` | — | StoryNotext | Privacy |
