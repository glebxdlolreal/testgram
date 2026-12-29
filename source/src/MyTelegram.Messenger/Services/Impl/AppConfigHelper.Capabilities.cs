using MyTelegram.Messenger.Options;

namespace MyTelegram.Messenger.Services.Impl;

public partial class AppConfigHelper
{
    // Preserve the TL type even when an override removes a capability or supplies a wrong type.
    private static readonly Dictionary<string, IJSONValue> CapabilityDefaults = BuildCapabilityDefaults();

    private static Dictionary<string, IJSONValue> BuildCapabilityDefaults()
    {
        var defaults = new Dictionary<string, IJSONValue>(StringComparer.Ordinal);
        foreach (var key in new[] { "rich_message_posting", "stories_posting", "stories_entities", "news_feed",
                     "translations_manual_enabled", "translations_auto_enabled" })
            defaults[key] = new TJsonString { Value = "disabled" };
        foreach (var key in new[] { "premium_purchase_blocked", "stars_purchase_blocked", "stargifts_blocked",
                     "widgets_disabled", "web_widgets_disabled", "stars_spend_topup_invoice_disabled" })
            defaults[key] = new TJsonBool { Value = true };
        foreach (var key in new[] { "wallet_available", "wallet_mainnet_available", "wallet_staking", "upload_markup_video", "bot_invites_enabled", "summarize_enabled",
                     "channel_revenue_withdrawal_enabled", "giveaway_gifts_purchase_available", "stars_gifts_enabled",
                     "stars_paid_messages_available", "stars_paid_reactions_available", "starref_program_allowed",
                     "starref_connect_allowed", "stargifts_fragment_resale_enabled", "stargifts_fixed_sale_enabled",
                     "stars_resale_ton_topup_enabled", "onchain_stargift_offers_enabled", "autoarchive_setting_available",
                     "new_noncontact_peers_require_premium_without_ownpremium" })
            defaults[key] = new TJsonBool { Value = false };
        foreach (var key in new[] { "community_peers_limit", "community_bot_peers_limit", "bot_additional_usernames_limit",
                     "wallet_gasless_daily_transfers", "passkeys_account_passkeys_max", "ephemeral_welcome_messages_max",
                     "stars_paid_message_amount_max", "stars_paid_reaction_amount_max", "stars_paid_post_amount_max",
                     "stories_area_url_max", "stories_suggested_reactions_limit_default", "stories_suggested_reactions_limit_premium",
                     "stories_sent_weekly_limit_default", "stories_sent_weekly_limit_premium", "stories_sent_monthly_limit_default",
                     "stories_sent_monthly_limit_premium", "story_expiring_limit_default", "story_expiring_limit_premium",
                     "rich_message_max_table_cols", "rich_message_length_limit", "rich_message_max_depth", "rich_message_max_blocks",
                     "rich_message_max_media", "poll_countries_max", "poll_answers_max", "conference_call_size_limit",
                     "groupcall_video_participants_max", "story_viewers_expire_period",
                     "ton_stakedice_stake_amount_min", "ton_stakedice_stake_amount_max" })
            defaults[key] = new TJsonNumber { Value = 0 };
        return defaults;
    }

    private static void NormalizeCapabilities(TJsonObject target, MyTelegramMessengerServerOptions? server, AiOptions? ai)
    {
        var values = target.Value.OfType<TJsonObjectValue>().ToDictionary(v => v.Key, v => v.Value);
        foreach (var (key, fallback) in CapabilityDefaults)
        {
            var current = values.GetValueOrDefault(key);
            var maximum = key is "ton_stakedice_stake_amount_min" or "ton_stakedice_stake_amount_max"
                ? 9007199254740991L : int.MaxValue; // JSON numbers use double precision.
            if (current?.GetType() != fallback.GetType() ||
                current is TJsonString { Value: not ("enabled" or "premium" or "disabled") } ||
                current is TJsonNumber n && (n.Value < 0 || n.Value > maximum || n.Value != Math.Truncate(n.Value)))
                SetConfig(target, key, fallback);
        }

        foreach (var key in new[] { "stargifts_ton_resale", "stargifts_stars_resale" })
        {
            if (values.GetValueOrDefault(key) is not TJsonString { Value: "visible" or "default" or "enabled" or "hidden" })
                SetConfig(target, key, new TJsonString { Value = "hidden" });
        }

        if (server != null)
        {
            if (server.Translation is not { Enabled: true } translation || string.IsNullOrWhiteSpace(translation.ApiKey) ||
                string.IsNullOrWhiteSpace(translation.BaseUrl))
            {
                SetConfig(target, "translations_manual_enabled", new TJsonString { Value = "disabled" });
                SetConfig(target, "translations_auto_enabled", new TJsonString { Value = "disabled" });
            }
            if (string.IsNullOrWhiteSpace(server.Stars?.WithdrawalUrl))
                SetConfig(target, "channel_revenue_withdrawal_enabled", new TJsonBool { Value = false });
        }
        if (ai != null && (!ai.Enabled || string.IsNullOrWhiteSpace(ai.BaseUrl) || string.IsNullOrWhiteSpace(ai.ApiKey)))
            SetConfig(target, "summarize_enabled", new TJsonBool { Value = false });
        // Only the per-account fact checker service can grant this permission.
        SetConfig(target, "can_edit_factcheck", new TJsonBool { Value = false });
    }
}
