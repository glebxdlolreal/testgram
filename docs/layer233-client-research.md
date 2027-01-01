# Layer 233 feed and widget research

This note records the Layer 233 facts verified while implementing the feed surfaces. The Telegram
API pages describe current semantics; the Android tree linked below contains the exact Layer 233
wire contracts used by a shipped client. This does not claim that every Telegram client was audited.

## Schema and client evidence

- The repository TL bundle has exact layers 233 and 237 and ends at 237. Layers 238, 239 and 240 are
  absent. Layer 233 already contains `feed.getFeed#9be28f71`, `feed.readFeed#b436c1ff`,
  `feed.getForYou#33b8e5eb`, `feed.getInterestCategories#ba7a1dba`,
  `feed.setInterestCategories#9f2958dc`, `messages.reportFeedEvents#e4a2d5d0`,
  `channels.joinChannel#416cb50c` and `channels.editChannelNews#d704f985`.
- Layer 233's widget constructors in the checked-in bundle are
  `inputMediaWidget#44f6c04e` and `messageMediaWidget#2238f214`. The generated schema models are
  [TInputMediaWidget.cs](../source/src/MyTelegram.Schema/Entities/TInputMediaWidget.cs) and
  [TMessageMediaWidget.cs](../source/src/MyTelegram.Schema/Entities/TMessageMediaWidget.cs).
- Android's [TL_feed.java](https://github.com/DrKLO/Telegram/blob/master/TMessagesProj/src/main/java/org/telegram/tgnet/tl/TL_feed.java)
  defines `FeedItem` as message, message group, or interest-category prompt, and implements the
  feed position / cursor fields. `NewsActivity.java` calls `feed.getFeed`, `feed.readFeed`, and the
  interest-category get/set methods.
- Android's [WidgetMedia.java](https://github.com/DrKLO/Telegram/blob/master/TMessagesProj/src/main/java/org/telegram/utils/twidget/WidgetMedia.java)
  consumes `messageMediaWidget.payload`. The local widget sandbox's
  [profile-v1.md](https://github.com/DrKLO/Telegram/blob/master/TMessagesProj/jni/twidget/widget-sandbox/docs/profile-v1.md)
  records the HTML limit of 32 KiB and the zlib-compressed payload limit of 4 KiB. These are client
  integration limits, not official Telegram API limits.
- [corefork's bot widget API](https://corefork.telegram.org/api/bots/widgets) documents the same byte
  limits and exact errors `INPUT_MEDIA_WIDGET_TOO_LARGE`, `INPUT_MEDIA_WIDGET_HTML_INVALID`,
  `INPUT_MEDIA_WIDGET_DATA_TOO_LARGE`, and `INPUT_MEDIA_WIDGET_DATA_INVALID`. It also documents
  `shared_widget`/`widget_id` ownership and reuse through `inputMediaWidgetId`.

## API semantics

- [feed.getFeed](https://corefork.telegram.org/method/feed.getFeed) returns followed-channel posts
  in reverse chronological order and accepts `FeedPosition` cursors, bounds, and a response hash.
- [feed.readFeed](https://corefork.telegram.org/method/feed.readFeed) stores a maximum read position
  for a feed filter and returns `updateReadFeed`, which carries unread and muted-unread counts under
  one shared flag.
- [feed.getInterestCategories](https://corefork.telegram.org/method/feed.getInterestCategories)
  accepts a hash and can return `interestCategoriesNotModified`.
- [channels.joinChannel](https://corefork.telegram.org/method/channels.joinChannel) accepts the
  optional `for_news` flag. A join request is not a completed membership and must not be marked as
  an active news source until approval.
- [channels.editChannelNews](https://corefork.telegram.org/method/channels.editChannelNews) toggles
  the current user's news inclusion for a channel.
- [messages.reportFeedEvents](https://corefork.telegram.org/method/messages.reportFeedEvents)
  accepts a vector of client-side feed event records.
- The category catalogue now uses the user-provided
  [feed.getInterestCategories response fixture](https://raw.githubusercontent.com/glebxdlolreal/prodserverchangesall/refs/heads/main/feed.getInterestCategories.json):
  nine categories with integer IDs, titles, and Unicode emoji. That fixture contains no custom-emoji
  document IDs, so `emoji_document_id` remains absent for these entries.

## Known implementation and configuration state

- `getFeed` and `getForYou` still return empty vectors. Category get/set now use the cited nine-item
  catalogue and persist selected IDs in `feed_user_interests`. The category hash is server-defined
  and stable over ordered catalogue IDs plus selected IDs.
- There is no feed ranking configuration or ranking data in the repository. A production `getForYou`
  ranking cannot be inferred from the category fixture; its B2 weights and windows need explicit
  configuration and real post data.
- `news_feed` is a string-valued AppConfig mode. Code default, Compose `.env`, and both running
  messenger services currently set it to `disabled`; deployment/configuration was not changed.
- Widget AppConfig uses boolean kill switches `widgets_disabled` and `web_widgets_disabled`; both are
  `true` in Compose and both running services. They remain unchanged because query/polling handlers
  and client-render validation are outside the completed widget media path.
- The specified `agent.*` constructors are Layer 239 material, but the repository bundle stops at
  Layer 237. Per the user's instruction, no Layer 239 constructors or generated schema were added.
- The exact official behavior of B2 ranking weights and windows is not documented in corefork; any
  such ranking remains an explicitly labeled heuristic and needs real post/sample data to validate.

## Verification boundary

The Android Layer 233 feed and widget implementation was inspected. TDLib, iOS, macOS, tweb,
telegram-tt, tdesktop, Telegram X, and Unigram have not been audited for this change. A successful
RPC or a server-side build is not client-render verification; `news_feed=disabled` also prevents a
live client check through the current running services.
