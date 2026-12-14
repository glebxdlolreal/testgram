# RPC feature policy

Messenger checks each decoded MTProto request immediately before its handler runs. This includes direct calls, requests inside `invokeWithoutUpdates`, converted requests and deferred calls.

## Rules

- `enabled` permits a capability, `premium` checks Premium on `input.UserId`, and `disabled` denies the request.
- A positive flag must be true and a blocking flag must be false. A zero capacity prevents adding a new item.
- Empty environment placeholders preserve generated configuration. Invalid capability overrides disable the affected operation.
- A denial is raised before charging Stars, writing media, publishing a message or emitting the related domain event.
- Auth-only hosts do not register the policy. Messenger hosts inject one singleton into the registered handlers derived from `BaseObjectHandler`.
- `help.getAppConfig` returns the same normalized effective values and a nonzero hash. Per-account purchase blocks and suggestions are folded into the caller-specific hash.
- The policy identifies the caller from `input.UserId`.

## Central capability gates

| AppConfig key | Affected RPC surface | Behavior |
| --- | --- | --- |
| `news_feed` | `feed.*`, `channels.editChannelNews`, `messages.reportFeedEvents` | `FEATURE_DISABLED` when the mode is `disabled` |
| `wallet_available` | wallet methods and `payments.withdrawStarsRevenueToWallet` | `FEATURE_DISABLED` when false |
| `wallet_staking` | wallet staking methods | `FEATURE_DISABLED` when false |
| `wallet_gasless_daily_transfers` | gasless wallet methods | Zero denies the operation |
| `community_peers_limit` and `community_bot_peers_limit` | `communities.create` and peer-link operations | Zero denies creation or linking |
| `bot_additional_usernames_limit` | `bots.addUsername` and `bots.checkUsername` with additional=true | Zero denies the operation |
| `bot_invites_enabled` | `messages.inviteUsersToBot` | `FEATURE_DISABLED` when false |
| `starref_program_allowed` and `starref_connect_allowed` | Star referral mutations | Documented bot error when `disabled` |
| `widgets_disabled` and `web_widgets_disabled` | Widget media, widget results and profile-widget methods | `FEATURE_DISABLED` when both platform switches are active |
| `translations_auto_enabled` | Automatic translation settings | `TRANSLATIONS_DISABLED` when unavailable |
| `translations_manual_enabled` | Manual translation and AI translation | `TRANSLATIONS_DISABLED` when unavailable |
| `summarize_enabled` | `messages.summarizeText` | `FEATURE_DISABLED` when false |
| `autoarchive_setting_available` | `account.setGlobalPrivacySettings` archive option | `AUTOARCHIVE_NOT_AVAILABLE` when `disabled` |
| `new_noncontact_peers_require_premium_without_ownpremium` | `account.setGlobalPrivacySettings` `premium` requirement | `PREMIUM_ACCOUNT_REQUIRED` for a non-Premium caller |
| `stars_paid_messages_available` and `stars_paid_message_amount_max` | `account.setGlobalPrivacySettings` and `channels.updatePaidMessagesPrice` | Price is checked before saving settings |
| `stars_paid_reactions_available` and `stars_paid_reaction_amount_max` | `messages.sendPaidReaction` and paid-reaction privacy | Availability and count are checked before the write |
| `stars_paid_post_amount_max` | Paid media messages | Effective amount is checked before media persistence |
| `stories_posting` | `stories.canSendStory`, `stories.sendStory`, `stories.editStory` and `stories.startLive` | `STORIES_DISABLED` or `PREMIUM_ACCOUNT_REQUIRED` |
| `stories_entities` | Manual story entities | Disabled mode rejects manual entities |
| `stories_area_url_max` | Story URL media areas | Count is checked before publication |
| `stories_suggested_reactions_limit_default` and `stories_suggested_reactions_limit_premium` | Suggested story reactions | Account-specific count limit |
| `upload_markup_video` | Profile and chat photo video markup | `FEATURE_DISABLED` when false |
| `rich_message_posting` | Published rich messages and inline rich results | `CHAT_WRITE_FORBIDDEN` or `PREMIUM_ACCOUNT_REQUIRED` |
| `poll_countries_max` and `poll_answers_max` | Poll media | Counts are checked before the message event |
| `stars_gifts_enabled` | `payments.getStarsGiftOptions` | `USER_GIFT_UNAVAILABLE` when `disabled` |
| `giveaway_gifts_purchase_available` | Giveaway and prepaid-giveaway purchases | `FEATURE_DISABLED` when false |
| `stars_spend_topup_invoice_disabled` | Stars top-up invoices with a spend purpose | `PAYMENT_UNSUPPORTED` when blocked |
| `stargifts_blocked` | Star Gift payment and mutation methods | `STARGIFT_INVALID` when blocked |
| `channel_revenue_withdrawal_enabled` | Revenue withdrawal methods | `UNSUPPORTED` when `disabled` |
| `stargifts_fragment_resale_enabled` | Fragment-only Star Gift resale | `FEATURE_DISABLED` when `disabled` |
| `stars_resale_ton_topup_enabled` | `payments.buyStarGiftOnchain` | `FEATURE_DISABLED` when `disabled` |
| `stargifts_fixed_sale_enabled` | On-chain Star Gift sale mutations | `FEATURE_DISABLED` when `disabled` |
| `onchain_stargift_offers_enabled` | On-chain Star Gift offer mutations | `FEATURE_DISABLED` when `disabled` |
| `passkeys_account_passkeys_max` | Passkey registration | `PASSKEYS_TOO_MUCH` when zero |
| `ephemeral_welcome_messages_max` | Ephemeral welcome methods | Zero denies the operation |

| `premium_purchase_blocked` and `stars_purchase_blocked` | Purchase options, store assignments, invoices and payment forms | Check account eligibility again when charging a saved payment intent |
| `stargifts_stars_resale` and `stargifts_ton_resale` | Gift listings and resale invoices | The existing marketplace policy allows default, visible and `enabled` |
| `ton_stakedice_stake_amount_min` and `ton_stakedice_stake_amount_max` | Stake dice media | Positive stake in the inclusive nanotons range |

## Object and account checks

The dispatcher handles permissions that can be determined from a request. Handlers and domain services still check access hashes, peer rights, ownership, current counts and recipient restrictions. Changing a flag alone cannot supply a missing backend such as wallet or widget processing.

| Configuration family | Enforcement and effects |
| --- | --- |
| `story_expiring_limit_*`, `stories_sent_weekly_limit_*`, `stories_sent_monthly_limit_*` | StoryPostingQuota counts active stories and sends in the last 7 and 30 days. Deletion releases an active slot and preserves the send count. |
| `story_viewers_expire_period` | After the viewer window, personal stories hide recent viewers from ordinary accounts and require Premium to list them. |
| `rich_message_max_*`, `rich_message_length_limit` | RichMessageService counts columns including colspan, blocks, nesting, text and media. Drafts, translation and previews use `ResolveAsync`. Publication uses `StoreAsync`. |
| `stars_paid_messages_available`, `stars_paid_message_amount_max` | PaidMessagesPolicyService and the monoforum send path check the effective price. A nonzero client spending allowance on a free message is harmless. |
| `conference_call_size_limit`, `groupcall_video_participants_max` | `phone.joinGroupCall` checks the resulting participant count in the atomic MongoDB update. Broadcast and RTMP calls have separate admission rules. |
| `channel_*_level_min`, `group_*_level_min` | The peer color palette and the corresponding channel and group handlers check boost levels for colors, icons, emoji, wallpapers and translation. |
| `*_default`, `*_premium` | PremiumLimitResolver and feature-specific resolvers select account limits for profiles, channels, pinned dialogs, uploads, messages, folders, reactions and saved media. |
| `passkeys_account_passkeys_max` | PasskeyService checks existing registrations. The iOS and settings display flags control visibility only. |
| `can_edit_factcheck`, `transcribe_audio_trial_cooldown_until`, `dismissed_suggestions`, `pending_suggestions`, `emojies_sounds` | The response includes account or session data in its hash. Fact checking requires a grant from the fact checker service. |

## Configuration and rollout

AppConfigHelper combines generated values, deployment options, `OverridesJson` and individual `App__AppConfig__` overrides in that order. Normalization then checks capability types and required providers. Translation and summarization require a configured provider. Withdrawal requires a configured URL. The shared configuration and hash come from one snapshot.

Client prompts, platform layout and media encoding hints do not confer permission. Examples include `dialog_filters_enabled`, `stories_all_hidden`, `settings_display_passkeys`, `ios_display_passkeys`, `speech_to_text`, `enable_gifts_in_profile` and `round_video_encoding`. Voice transcription has separate trial and group boost limits.

## Verification

Run the solution tests in Debug and Release. RpcFeaturePolicyTests covers direct, wrapped, converted and deferred requests, configuration reloads, quota boundaries and handler invocation counts. RichMessagePostingTests checks publication and table widths before document lookup.

After rebuilding the two Messenger services, check the effective overrides in both containers. With dedicated ordinary and Premium Testgram accounts, request `help.getAppConfig` with zero, the previous hash and the returned hash. The current hash must return AppConfigNotModified. Check the raw RPC code and message before Telethon maps a known error to a Python exception.

Repeat denied requests directly and through `invokeWithoutUpdates`. Compare the caller's messages, Stars transactions, balance, stories, global privacy settings and user aggregate events. Resolve the aggregate ID from the user read model. Check successful self messages and restore any changed privacy settings. Keep credentials and test sessions outside the repository.
