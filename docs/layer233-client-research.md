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

## Implemented server behavior

- `feed.getFeed` uses every active joined broadcast channel for the Added tab, validates `filter_id`
  and source folders, excludes the archive when requested, loads real broadcast posts, applies all cursor/bound parameters, returns
  `TFeedMessages` with mandatory `TFeedSettings`, and returns `TFeedMessagesNotModified` when the
  page hash matches.
- `feed.getForYou` uses real posts from the user's active channel subscriptions. It emits `feedItemInterestCategories` when no
  interests are selected, supports text queries, groups adjacent album messages, fills channel
  objects, and applies the B2 rules below.
- `feed.readFeed` persists monotonic positions in `feed_read_positions`, computes total and muted
  unread counts, and pushes `updateReadFeed` to other sessions.
- Feed events are stored in `feed_events` and feed ranking consumes likes, dislikes, opens, and
  recommendation roles by channel.
- Widget query and data handlers cover message widgets, inline message widgets, profile widgets,
  public-data `NotModified` responses, and bot answer timeouts. `bot_shared_widgets`,
  `bot_profile_widgets`, `pending_widget_queries`, and `pending_profile_widget_queries` have
  indexes in [MongoDbIndexesCreator.cs](../source/src/MyTelegram.ReadModel.MongoDB/MongoDbIndexesCreator.cs:180).

The bundle also contains later Layer 236/237 feed RPCs that are outside the requested news-feed
block: `feed.getSponsoredMessages`, `feed.getHiddenChannels`, `feed.getSettings`,
`feed.setChannelHidden`, `feed.setExpandedView`, `feed.setForYouSettings`, `feed.setSelectedTab`,
and `feed.translatePosts`. Their existing handlers are deliberately listed here rather than
silently presented as Layer 233 behavior; implementing translation, sponsored inventory, or the
remaining feed preferences needs the corresponding product data and is outside the feed 235
surface implemented in this change.

## B2 ranking classification

The ranking is an explicitly non-official heuristic derived from the measurements in the task, not
Telegram documentation. Tunable values live in `Services/Feed/FeedRankingOptions.cs` and bind from
`App:FeedRanking`.

Hard filters: trimmed text shorter than 40 characters; posts younger than 5400 seconds or older
than seven days; rich messages; giveaway actions/media; and reply buttons labelled as subscription
or giveaway actions.

Configurable score terms: text length with a plateau near 1000 characters, freshness, view reach
relative to channel participants, media, paragraph breaks, external links, reposts, advertising,
events, selected-interest keyword matches, and recorded likes/dislikes/open/neighbour events.
Results are diversified so one channel is not adjacent to itself when another candidate exists;
album messages are grouped. The implementation does not claim to reproduce Telegram's private
ranking model.

## Configuration and verification boundary

`news_feed`, `widgets_disabled`, and `web_widgets_disabled` are enabled in the local Compose `.env`
for this test deployment and mirrored in `.env.example`; production secrets are not committed. The
messenger solution builds successfully. The live Telethon smoke test uses an isolated local reader
session and verifies category hashing, a non-empty Added feed, channel entities, newest-first order,
page hashing with `feedMessagesNotModified`, and the personalized-feed response.
