# Feed and widget client research

This document records the protocol evidence used for the implemented feed and widget paths. The
repository's canonical TL bundle is the source for wire registration; corefork links below are the
source for method semantics and errors. The original task called this work "Layer 233", but the
production feed definitions are the later feed definitions in the checked-in bundle.

## Schema boundary

- `source/src/MyTelegram.LayerTranscoding/Resources/tl-schemas-bundle.bin.gz` declares
  `canonicalLayer: 237`, `minLayer: 2`, and `maxLayer: 237`. `TlLayerRegistry` builds the canonical
  server schema from that layer in [TlLayerRegistry.cs](../source/src/MyTelegram.LayerTranscoding/Schema/TlLayerRegistry.cs:136).
- The bundle contains an earlier `feed.getFeed#7e76d7d3` definition without source settings and the
  canonical `feed.getFeed#9be28f71` definition with `settings:FeedSourcesSettings`; the generated
  request used by this server is the latter. `feed.getForYou#33b8e5eb` includes the `refresh` flag.
- The checked-in canonical widget constructors are `inputMediaWidget#44f6c04e`,
  `inputMediaWidgetId#7c855cb5`, and `messageMediaWidget#2238f214`. They are represented by
  [TInputMediaWidget.cs](../source/src/MyTelegram.Schema/Entities/TInputMediaWidget.cs) and
  [TMessageMediaWidget.cs](../source/src/MyTelegram.Schema/Entities/TMessageMediaWidget.cs).
- There is no `agent.getProviders`, `agent.getSettings`, `agent.connect`, `agent.disconnect`, or
  `agent.setActiveProvider` definition in the bundle. `https://corefork.telegram.org/method/agent.getProviders`
  returns HTTP 404, and the production API index has no `agent.*` methods. Adding them would be a
  private TL extension, so `agent.*` is intentionally blocked and no schema or generated code was
  changed.

The public schema index numbers some feed and agent definitions under later numbers than the
Android preview material. Those numbers are inventory metadata, not an additional source for this
server. Constructor IDs are taken from the checked-in bundle, and no bundle mutation or schema
regeneration was performed.

## Client and API evidence

- Android's [TL_feed.java](https://github.com/DrKLO/Telegram/blob/master/TMessagesProj/src/main/java/org/telegram/tgnet/tl/TL_feed.java)
  models `FeedItem` as a message, message group, or interest-category prompt and carries feed
  positions and the `feedMessages` settings object. [NewsActivity.java](https://github.com/DrKLO/Telegram/blob/master/TMessagesProj/src/main/java/org/telegram/ui/NewsActivity.java)
  calls `feed.getFeed`, `feed.readFeed`, and the interest-category methods.
- [corefork feed.getFeed](https://corefork.telegram.org/method/feed.getFeed) documents `filter_id`,
  `FeedSourcesSettings`, cursor bounds, `offset_to_max_read`, and `feedMessagesNotModified`.
  The implementation resolves folder membership, archive exclusion, lexicographic
  `(date, peer, message_id)` cursors, and hashes the actual returned page.
- [corefork feed.getForYou](https://corefork.telegram.org/method/feed.getForYou) documents the
  optional query and refresh flag. The implementation uses real posts from active subscriptions, interest
  selection, telemetry, hard filters, and configurable scoring.
- [corefork channels.joinChannel](https://corefork.telegram.org/method/channels.joinChannel) and
  [channels.editChannelNews](https://corefork.telegram.org/method/channels.editChannelNews) define
  the news-source flag. A completed `for_news` join is persisted in `user_channel_news`; a pending
  join request is not marked until approval. `editChannelNews` returns a channel update and pushes
  the invalidation to the user's other sessions.
- [corefork feed.readFeed](https://corefork.telegram.org/method/feed.readFeed) defines the shared
  unread flags. `unread_count` is total unread and `unread_muted_count` is the muted subset. The
  server computes both from broadcast posts after the stored lexicographic read position and uses
  the compound feed index declared in `MongoDbIndexesCreator`.
- [corefork bot widgets](https://corefork.telegram.org/api/bots/widgets) and Android's
  [WidgetMedia.java](https://github.com/DrKLO/Telegram/blob/master/TMessagesProj/src/main/java/org/telegram/utils/twidget/WidgetMedia.java)
  define the compressed HTML payload path. The sandbox profile records the 32 KiB HTML and 4 KiB
  compressed-payload limits. Shared public data is hashed and returned through the implemented
  `getWidgetPublicData`/edit methods; widget query data is validated to 1--64 bytes and routed to
  the owning bot with pending Mongo records.

The following client repositories were not available for a complete source audit of these newer
surfaces in this checkout: TDLib, Telegram iOS, macOS, tweb, telegram-tt, tdesktop, Telegram X,
and Unigram. Their lack of an audit is recorded rather than treated as evidence of different wire
semantics. Android is the only client source used for rendering details here.

## Server behavior status

The table describes this checkout after the feed and widget implementation pass. “Implemented” means
the handler uses the relevant state and returns the matching TL constructor; “Unavailable inventory”
means the protocol is handled with its explicit empty constructor because this repository has no
feed-ad inventory.

| Method or feature | Status | Handler or implementation | Current behavior / remaining work |
|---|---|---|---|
| `feed.getFeed` | Implemented | [GetFeedHandler.cs](../source/src/MyTelegram.Messenger/Handlers/LatestLayer/Feed/GetFeedHandler.cs), [GetFeedMessagesPageQueryHandler.cs](../source/src/MyTelegram.QueryHandlers.MongoDB/Messaging/GetFeedMessagesPageQueryHandler.cs) | Reads persisted settings and active sources; Mongo cursor streams are merged by `(date, peer, msg_id)`, with request/settings/read position included in the page hash. |
| `feed.getForYou` | Implemented | [GetForYouHandler.cs](../source/src/MyTelegram.Messenger/Handlers/LatestLayer/Feed/GetForYouHandler.cs), [FeedRecommendations.cs](../source/src/MyTelegram.Messenger/Services/Feed/FeedRecommendations.cs) | Uses persisted recommendation IDs, refresh reuse, event windows, category keywords, fresh-post fallback, page diversity and content deduplication. Ranking remains a non-official heuristic. |
| `feed.readFeed` | Implemented | [ReadFeedHandler.cs](../source/src/MyTelegram.Messenger/Handlers/LatestLayer/Feed/ReadFeedHandler.cs) | Stores monotonic read positions, counts unread and muted posts, and pushes `updateReadFeed` to other sessions. |
| `feed.getInterestCategories` / `feed.setInterestCategories` | Implemented | [GetInterestCategoriesHandler.cs](../source/src/MyTelegram.Messenger/Handlers/LatestLayer/Feed/GetInterestCategoriesHandler.cs), [SetInterestCategoriesHandler.cs](../source/src/MyTelegram.Messenger/Handlers/LatestLayer/Feed/SetInterestCategoriesHandler.cs) | Serves the database-backed category catalogue and stores selections. |
| `feed.likePost` / `feed.dislikePost` | Implemented | [LikePostHandler.cs](../source/src/MyTelegram.Messenger/Handlers/LatestLayer/Feed/LikePostHandler.cs), [DislikePostHandler.cs](../source/src/MyTelegram.Messenger/Handlers/LatestLayer/Feed/DislikePostHandler.cs) | Validates channel posts and records explicit feedback in `feed_events`. |
| `messages.reportFeedEvents` | Implemented | [ReportFeedEventsHandler.cs](../source/src/MyTelegram.Messenger/Handlers/LatestLayer/Messages/ReportFeedEventsHandler.cs) | Validates channel posts, links known recommendation IDs and roles, marks unknown recommendations, and deduplicates events by user/session/post/action/minute. |
| `feed.getSettings` / `feed.setSelectedTab` / `feed.setExpandedView` / `feed.setForYouSettings` | Implemented | [FeedSettingsStore.cs](../source/src/MyTelegram.Messenger/Services/Feed/FeedSettingsStore.cs), [FeedSettingsUpdateNotifier.cs](../source/src/MyTelegram.Messenger/Services/Feed/FeedSettingsUpdateNotifier.cs) | Stores complete settings, removes stale folder IDs on read and pushes `updateForYouSettings` to other sessions. |
| `feed.setChannelHidden` / `feed.getHiddenChannels` | Implemented | [SetChannelHiddenHandler.cs](../source/src/MyTelegram.Messenger/Handlers/LatestLayer/Feed/SetChannelHiddenHandler.cs), [GetHiddenChannelsHandler.cs](../source/src/MyTelegram.Messenger/Handlers/LatestLayer/Feed/GetHiddenChannelsHandler.cs) | Validates membership, excludes hidden sources from both feeds, applies channel search and cursor pagination, and removes stale channels. |
| `feed.translatePosts` | Implemented | [TranslatePostsHandler.cs](../source/src/MyTelegram.Messenger/Handlers/LatestLayer/Feed/TranslatePostsHandler.cs) | Uses the configured translation client and cache; returns one translated text per input, preserves eligible entities and enforces configured request limits. |
| `feed.getSponsoredMessages` | Implemented with opt-in inventory | [GetSponsoredMessagesHandler.cs](../source/src/MyTelegram.Messenger/Handlers/LatestLayer/Feed/GetSponsoredMessagesHandler.cs), [feed-sponsored.md](feed-sponsored.md) | Reads `feed_sponsored` campaigns when `Feed:SponsoredEnabled=true`; the safe default returns the documented empty constructor. |
| Inline widget result set/send | Implemented | [SetInlineBotResultsHandler.cs](../source/src/MyTelegram.Messenger/Handlers/LatestLayer/Messages/SetInlineBotResultsHandler.cs), [SendInlineBotResultHandler.cs](../source/src/MyTelegram.Messenger/Handlers/LatestLayer/Messages/SendInlineBotResultHandler.cs), [InlineResultConverter.cs](../source/src/MyTelegram.Messenger/Services/Bots/InlineResultConverter.cs) | Converts widget and widget-ID result constructors, checks ownership through the media helper, and sends `messageMediaWidget` with a registered widget ID. |
| Widget copies and query types | Implemented | [ForwardMessageSaga.cs](../source/src/MyTelegram.Domain/Sagas/ForwardMessageSaga.cs), [GetBotWidgetQueryAnswerHandler.cs](../source/src/MyTelegram.Messenger/Handlers/LatestLayer/Messages/GetBotWidgetQueryAnswerHandler.cs), [WidgetQueryValidation.cs](../source/src/MyTelegram.Messenger/Services/Widgets/WidgetQueryValidation.cs) | Copies retain the original widget ID and set `is_copy`; data, sign-data, sent-transaction, inline and copy query updates are routed to the owning bot. |
| Widget cache period and update rate limit | Implemented | [EditWidgetDataHandler.cs](../source/src/MyTelegram.Messenger/Handlers/LatestLayer/Messages/EditWidgetDataHandler.cs), [EditProfileWidgetDataHandler.cs](../source/src/MyTelegram.Messenger/Handlers/LatestLayer/Bots/EditProfileWidgetDataHandler.cs), [WidgetDataRateLimiter.cs](../source/src/MyTelegram.Messenger/Services/Widgets/WidgetDataRateLimiter.cs) | Persists bounded public-data periods and limits per-bot/widget changes per minute from configuration. |

`agent.*` is blocked from production API work: these methods are absent from the canonical bundle and
`corefork.telegram.org` returns 404. Adding them would require a private TL extension.

## B2 ranking classification

The ranking is an explicitly non-official heuristic derived from the measurements in the task, not
Telegram documentation. Tunable values live in `Services/Feed/FeedRankingOptions.cs` and bind from
`App:FeedRanking`.

Hard filters: text captions shorter than 40 characters; posts younger than 5400 seconds or older
than seven days; rich messages; and explicit giveaway actions/media. Ordinary reply-button wording is
not used as a substring-based filter.

Configurable score terms: text length with a plateau near 1000 characters, freshness, view reach
relative to channel participants, media, paragraph breaks, external links, reposts, advertising,
events, selected-interest keyword matches, and recorded likes/dislikes/open/neighbour events.
Results are diversified so one channel is not adjacent to itself when another candidate exists;
album messages are grouped. The implementation does not claim to reproduce Telegram's private
ranking model.

## Feed query plan check

The cursor change was compared against a temporary MongoDB fixture with 20,000 posts spread
across 50 broadcast channels. Before the change, the global read-model query materialized up to
5,000 message documents and examined 5,049 index keys, followed by an in-memory global sort
(`SORT_MERGE`/`IXSCAN` branches). That was the hard page ceiling.

After the change, the per-channel cursor query uses `idx_feed_owner_post_date_peer_msg` with
`OwnerPeerId` and `Post` equality plus the date/message cursor bounds. The first page's 50
bounded streams examined 800 keys and returned 800 candidate documents (16 per channel) for the
k-way merge. Each stream was an `IXSCAN`; there was no `COLLSCAN` and no blocking global sort.
The fixture was removed after measurement. The unit coverage exercises cursor ordering and
`add_offset`; live RPC timing, `readFeed`'s two count queries, and an explain against the
deployed test database still require the authorized Telethon/test-db environment.

## Configuration and verification boundary

`docker/compose/.env.example` keeps `news_feed=disabled`, `widgets_disabled=true`, and
`web_widgets_disabled=true`. The local `docker/compose/.env` may override these for an isolated test
deployment; it is not tracked. Production secrets are not committed. The Telethon smoke test lives in
[`tests/telethon_feed_widget_test.py`](../tests/telethon_feed_widget_test.py); its current coverage is
listed in that file and requires the configured isolated test sessions. Performance `explain()` checks
require the test MongoDB dataset and are reported separately from compilation/unit tests.
