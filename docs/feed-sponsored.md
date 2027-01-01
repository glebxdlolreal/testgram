# Feed sponsored messages

`feed.getSponsoredMessages` returns existing `messages.SponsoredMessages` TL objects from the
`feed_sponsored` campaign collection. `Feed:SponsoredEnabled` defaults to `false`; when enabled,
campaigns match their `for_you` flag and active date window. Campaigns marked `premium_only` are
not shown to Premium accounts. `Feed:SponsoredMax` caps the number returned per request, and each
issued message atomically increments the campaign's `impressions` count up to `impressions_limit`.
Campaign documents use `_id`, `enabled`, `for_you`, `premium_only`, `text`, `entities` (serialized TL
entity vector), `start_date`, `end_date`, `impressions_limit`, and the TL display fields `url`,
`title`, `button_text`, `sponsor_info`, and `additional_info`. Missing dates mean no bound; an
`impressions_limit` of zero or less means unlimited impressions.
Campaigns need non-empty `url`, `title`, `text`, and `button_text` fields to map to the required TL
fields; malformed rows are skipped without consuming an impression. Issued random IDs are stored in
`feed_sponsored_impressions` and reports are recorded in the existing `sponsored_message_events`
collection.

The feed method returns `messages.SponsoredMessages`; reporting uses the existing
`messages.reportSponsoredMessage` method. The sponsored-message API flow documents `AD_EXPIRED`
for expired or missing ads and `PREMIUM_ACCOUNT_REQUIRED` when hiding all ads. The existing
handler also retains its `OPTION_INVALID` and `RANDOM_ID_EMPTY` input checks. There is no
`feed.sponsoredMessageReport` constructor or documented `RANDOM_ID_INVALID` error.

Sources: [feed.getSponsoredMessages](https://corefork.telegram.org/method/feed.getSponsoredMessages),
[messages.reportSponsoredMessage](https://corefork.telegram.org/method/messages.reportSponsoredMessage),
[sponsored-message reporting flow](https://corefork.telegram.org/api/sponsored-messages#reporting-sponsored-messages),
[messages.SponsoredMessages](https://corefork.telegram.org/constructor/messages.sponsoredMessages).
