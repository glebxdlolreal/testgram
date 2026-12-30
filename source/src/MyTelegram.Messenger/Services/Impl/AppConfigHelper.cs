using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using MyTelegram.Messenger.Options;

namespace MyTelegram.Messenger.Services.Impl;

public partial class AppConfigHelper : IAppConfigHelper, ISingletonDependency, IDisposable
{
    public const string SectionName = "App:AppConfig";
    public const string OverridesJsonKey = "OverridesJson";
    public const string BroadcastOnChangeKey = "BroadcastOnChange";
    public const string BroadcastDelaySecondsKey = "BroadcastDelaySeconds";
    public const string RemoveSentinel = "__REMOVE__";

    private static readonly HashSet<string> MetaKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        OverridesJsonKey,
        BroadcastOnChangeKey,
        BroadcastDelaySecondsKey
    };

    private sealed record AppConfigSnapshot(
        TJsonObject Config,
        int Hash,
        HashSet<string> ExplicitOverrideKeys);

    private readonly IOptionsMonitor<MyTelegramMessengerServerOptions>? _optionsMonitor;
    private readonly IConfiguration? _configuration;
    private readonly IOptionsMonitor<AiOptions>? _aiOptionsMonitor;
    private readonly Lock _reloadLock = new();
    private readonly List<IDisposable> _changeSubscriptions = [];
    private volatile AppConfigSnapshot _snapshot;

    public event Action<int>? ConfigChanged;

    [ActivatorUtilitiesConstructor]
    public AppConfigHelper(
        IOptionsMonitor<MyTelegramMessengerServerOptions>? optionsMonitor = null,
        IConfiguration? configuration = null,
        IOptionsMonitor<AiOptions>? aiOptionsMonitor = null)
    {
        _optionsMonitor = optionsMonitor;
        _configuration = configuration;
        _aiOptionsMonitor = aiOptionsMonitor;

        _snapshot = BuildSnapshot();

        if (_optionsMonitor != null)
        {
            var sub = _optionsMonitor.OnChange(_ => Reload());
            if (sub != null)
            {
                _changeSubscriptions.Add(sub);
            }
        }

        if (_aiOptionsMonitor != null)
        {
            var sub = _aiOptionsMonitor.OnChange(_ => Reload());
            if (sub != null)
            {
                _changeSubscriptions.Add(sub);
            }
        }

        if (_configuration != null)
        {
            _changeSubscriptions.Add(ChangeToken.OnChange(
                () => _configuration.GetReloadToken(),
                Reload));
        }
    }

    public IJSONValue GetAppConfig() => _snapshot.Config;

    public (IJSONValue Config, int Hash) GetSnapshot()
    {
        var snapshot = _snapshot;
        return (snapshot.Config, snapshot.Hash);
    }

    public int GetAppConfigHash() => _snapshot.Hash;

    public bool HasExplicitOverride(string key) => _snapshot.ExplicitOverrideKeys.Contains(key);

    public void Reload()
    {
        int? changedHash = null;
        lock (_reloadLock)
        {
            var previous = _snapshot;
            var next = BuildSnapshot();
            _snapshot = next;
            if (next.Hash != previous.Hash)
            {
                changedHash = next.Hash;
            }
        }

        if (changedHash.HasValue)
        {
            ConfigChanged?.Invoke(changedHash.Value);
        }
    }

    public void Dispose()
    {
        foreach (var sub in _changeSubscriptions)
        {
            sub.Dispose();
        }
        _changeSubscriptions.Clear();
    }

    private AppConfigSnapshot BuildSnapshot()
    {
        var target = BuildBaseAppConfig();
        AddCustomConfig(target);

        var serverOptions = _optionsMonitor?.CurrentValue;
        var webAppsConfig = serverOptions?.WebApps ?? new WebAppsConfig();
        ApplyWebAppsConfig(target, webAppsConfig);

        if (serverOptions != null)
        {
            SetConfig(target, "passkeys_account_passkeys_max",
                new TJsonNumber { Value = serverOptions.PasskeysAccountPasskeysMax });
        }

        // Auto-derive feature switches from deployment options when options are bound from DI
        // (.env), unless explicitly overridden via App__AppConfig__<key>.
        if (serverOptions != null)
        {
            var translationReady = serverOptions.Translation is { Enabled: true } &&
                                   !string.IsNullOrWhiteSpace(serverOptions.Translation.ApiKey);
            var translationState = translationReady ? "enabled" : "disabled";
            SetConfig(target, "translations_manual_enabled", new TJsonString { Value = translationState });
            SetConfig(target, "translations_auto_enabled", new TJsonString { Value = translationState });

            var withdrawalEnabled = !string.IsNullOrWhiteSpace(serverOptions.Stars?.WithdrawalUrl);
            SetConfig(target, "channel_revenue_withdrawal_enabled", new TJsonBool { Value = withdrawalEnabled });
        }

        // Auto-derive summarize_enabled from App:Ai (.env App__Ai__Enabled/BaseUrl/ApiKey) unless
        // explicitly overridden via App:AppConfig:summarize_enabled.
        var aiOptions = _aiOptionsMonitor?.CurrentValue;
        if (aiOptions != null)
        {
            var isAiEnabled = aiOptions.Enabled
                              && !string.IsNullOrWhiteSpace(aiOptions.BaseUrl)
                              && !string.IsNullOrWhiteSpace(aiOptions.ApiKey);
            SetConfig(target, "summarize_enabled", new TJsonBool { Value = isAiEnabled });
        }

        var explicitOverrides = new HashSet<string>(StringComparer.Ordinal);
        if (_configuration != null)
        {
            ApplyConfigurationOverrides(target, _configuration.GetSection(SectionName), explicitOverrides);
        }

        NormalizeCapabilities(target, serverOptions, aiOptions);
        var hash = ComputeHash(target);
        return new AppConfigSnapshot(target, hash, explicitOverrides);
    }

    /// <summary>
    /// Hashes the serialized config, so the value is identical in every process and changes with
    /// any edit. Zero is avoided: clients send it to mean "nothing cached".
    /// </summary>
    private static int ComputeHash(TJsonObject config)
    {
        var writer = new System.Buffers.ArrayBufferWriter<byte>();
        config.Serialize(writer);
        var hash = (int)System.IO.Hashing.XxHash32.HashToUInt32(writer.WrittenSpan);
        return hash == 0 ? 1 : hash;
    }

    private static void AddCustomConfig(TJsonObject target)
    {
        SetConfig(target, "stars_paid_messages_available", new TJsonBool { Value = true });
        SetConfig(target, "stars_paid_reactions_available", new TJsonBool { Value = true });
        SetConfig(target, "stars_paid_message_amount_max", new TJsonNumber { Value = 10000 });
        SetConfig(target, "stars_paid_post_amount_max", new TJsonNumber { Value = 25000 });
        SetConfig(target, "hidden_members_group_size_min", new TJsonNumber { Value = 10 });
        SetConfig(target, "stargifts_blocked", new TJsonBool { Value = false });
        SetConfig(target, "stars_gifts_enabled", new TJsonBool { Value = true });
        SetConfig(target, "premium_gift_attach_menu_icon", new TJsonBool { Value = true });
        SetConfig(target, "premium_gift_text_field_icon", new TJsonBool { Value = true });
        // Must always be sent: tdlib and tdesktop both read a missing key as "blocked". Accounts Premium
        // is off sale for get true in GetAppConfigHandler.
        SetConfig(target, "premium_purchase_blocked", new TJsonBool { Value = false });

        // Telegram Premium, matched to real Telegram's appConfig (measured 2026-10-31). Purchases go
        // through @PremiumBot, which prod advertises with no premium_invoice_slug fallback and no
        // premium_manage_subscription_url; the generated "abc" slug and premiumbot URL pointed nowhere.
        // See https://corefork.telegram.org/api/premium
        SetConfig(target, "premium_bot_username", new TJsonString { Value = MyTelegramConsts.PremiumBotUserName });
        RemoveConfig(target, "premium_invoice_slug");
        RemoveConfig(target, "premium_manage_subscription_url");
        SetConfig(target, "premium_promo_order", new TJsonArray
        {
            Value = new TVector<IJSONValue>(new[]
            {
                "stories", "more_upload", "double_limits", "business", "last_seen", "voice_to_text",
                "faster_download", "translations", "animated_emoji", "emoji_status", "saved_tags", "peer_colors",
                "wallpapers", "profile_badge", "message_privacy", "pm_noforwards", "advanced_chat_management",
                "no_ads", "app_icons", "infinite_reactions", "animated_userpics", "premium_stickers", "effects",
                "ai_compose", "rich_formatting", "todo"
            }.Select(feature => (IJSONValue)new TJsonString { Value = feature }))
        });
        SetConfig(target, "bots_create_limit_default", new TJsonNumber { Value = 20 });
        SetConfig(target, "bots_create_limit_premium", new TJsonNumber { Value = 40 });
        SetConfig(target, "giveaway_gifts_purchase_available", new TJsonBool { Value = true });
        SetConfig(target, "settings_display_passkeys", new TJsonBool { Value = true });
        SetConfig(target, "passkeys_account_passkeys_max", new TJsonNumber { Value = 20 });
        SetConfig(target, "factcheck_length_limit", new TJsonNumber { Value = FactCheckHelper.FactCheckLengthLimit });

        // GIF search runs through the built-in @gif inline bot. Only the legacy config#cc1a241e field
        // carried this before, and the generated appConfig mentions the key in a comment without ever
        // emitting it, so clients that read it from appConfig found nothing.
        // See https://corefork.telegram.org/api/gifs#searching-gifs
        SetConfig(target, "gif_search_username", new TJsonString { Value = "gif" });
        SetConfig(target, "telegram_antispam_user_id", new TJsonString
        {
            Value = MyTelegramConsts.AntiSpamBotUserId.ToString(CultureInfo.InvariantCulture)
        });

        // Telegram advertises 200 here, which no group on this instance reaches, so the toggle could
        // never be enabled. Lowered like hidden_members_group_size_min above: both the client UI and
        // ToggleAntiSpamHandler read this same advertised value.
        // See https://corefork.telegram.org/api/antispam
        SetConfig(target, "telegram_antispam_group_size_min", new TJsonNumber { Value = 10 });

        // Affiliate Programs configuration
        SetConfig(target, "starref_program_allowed", new TJsonBool { Value = true });
        SetConfig(target, "starref_connect_allowed", new TJsonBool { Value = true });
        SetConfig(target, "starref_min_commission_permille", new TJsonNumber { Value = 10 });
        SetConfig(target, "starref_max_commission_permille", new TJsonNumber { Value = 500 });
        SetConfig(target, "no_forwards_request_expire_period", new TJsonNumber { Value = MyTelegramConsts.NoForwardsRequestExpirePeriod });
        // Private contact notes max length (matches official appConfig / Android AppGlobalConfig).
        // See https://corefork.telegram.org/api/contacts#private-notes-for-contacts
        SetConfig(target, "contact_note_length_limit", new TJsonNumber { Value = 128 });
        // Live Telegram FAQ anchor for profile star rating.
        // See https://corefork.telegram.org/api/stars#star-rating
        SetConfig(target, "stars_rating_learnmore_url", new TJsonString { Value = "https://telegram.org/faq#q-what-does-profile-rating-mean" });

        // Truthful defaults matching implemented server capabilities (all remain overridable via App__AppConfig__*):
        // - ExportStoryLinkHandler requires a public username (USER_PUBLIC_MISSING otherwise).
        SetConfig(target, "stories_export_nopublic_link", new TJsonBool { Value = false });
        // - GetPaymentFormHandler supports the fixed Stars top-up packs only, not arbitrary deficit invoices.
        SetConfig(target, "stars_spend_topup_invoice_disabled", new TJsonBool { Value = true });
        // - StarGiftCollectibleService rejects minted/blockchain gifts as craft sources.
        SetConfig(target, "stargifts_craft_minted_first_source", new TJsonBool { Value = false });
        SetConfig(target, "wallet_gasless_daily_transfers", new TJsonNumber { Value = 0 });
        SetConfig(target, "bot_additional_usernames_limit", new TJsonNumber { Value = 0 });
        SetConfig(target, "ephemeral_welcome_messages_max", new TJsonNumber { Value = 3 });
        SetConfig(target, "community_peers_limit", new TJsonNumber { Value = 100 });
        SetConfig(target, "community_bot_peers_limit", new TJsonNumber { Value = 100 });
        SetConfig(target, "rich_message_posting", new TJsonString { Value = "enabled" });
        // - Omit inline/bot usernames that are not seeded on this server (only @gif and @PremiumBot exist).
        RemoveConfig(target, "old_wallet_bot_username");
        RemoveConfig(target, "weather_search_username");
        RemoveConfig(target, "stories_venue_search_username");
        RemoveConfig(target, "music_search_username");
    }

    internal static void ApplyWebAppsConfig(TJsonObject target, WebAppsConfig webAppsConfig)
    {
        var whitelistedBots = (webAppsConfig.WhitelistedBotIds ?? [])
            .Where(id => id > 0)
            .Distinct()
            .Select(id => (IJSONValue)new TJsonNumber { Value = id });
        SetConfig(target, "whitelisted_bots", new TJsonArray { Value = new TVector<IJSONValue>(whitelistedBots) });

        SetConfig(target, "need_age_video_verification", new TJsonBool { Value = webAppsConfig.NeedAgeVideoVerification });
        if (webAppsConfig.NeedAgeVideoVerification &&
            !string.IsNullOrWhiteSpace(webAppsConfig.VerifyAgeBotUsername) &&
            !string.IsNullOrWhiteSpace(webAppsConfig.VerifyAgeCountry) &&
            webAppsConfig.VerifyAgeMin > 0)
        {
            SetConfig(target, "verify_age_bot_username", new TJsonString { Value = webAppsConfig.VerifyAgeBotUsername });
            SetConfig(target, "verify_age_country", new TJsonString { Value = webAppsConfig.VerifyAgeCountry });
            SetConfig(target, "verify_age_min", new TJsonNumber { Value = webAppsConfig.VerifyAgeMin });
        }
        else
        {
            RemoveConfig(target, "verify_age_bot_username");
            RemoveConfig(target, "verify_age_country");
            RemoveConfig(target, "verify_age_min");
        }
    }

    internal static void ApplyConfigurationOverrides(
        TJsonObject target,
        IConfigurationSection section,
        HashSet<string> explicitOverrides)
    {
        if (!section.Exists())
        {
            return;
        }

        // 1. Bulk JSON overrides (App__AppConfig__OverridesJson={"key":value,...})
        var overridesJson = section[OverridesJsonKey];
        if (!string.IsNullOrWhiteSpace(overridesJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(overridesJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (string.IsNullOrWhiteSpace(prop.Name) || MetaKeys.Contains(prop.Name))
                        {
                            continue;
                        }

                        if (prop.Value.ValueKind == JsonValueKind.Null)
                        {
                            RemoveConfig(target, prop.Name);
                            explicitOverrides.Add(prop.Name);
                        }
                        else if (TryConvertJsonElement(prop.Value, out var tlValue))
                        {
                            SetConfig(target, prop.Name, tlValue);
                            explicitOverrides.Add(prop.Name);
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore malformed JSON rather than crashing startup.
            }
        }

        // 2. Individual App__AppConfig__<key>=<value> overrides (highest precedence)
        foreach (var child in section.GetChildren())
        {
            var key = child.Key;
            if (string.IsNullOrWhiteSpace(key) || MetaKeys.Contains(key))
            {
                continue;
            }

            var existing = target.Value
                .OfType<TJsonObjectValue>()
                .FirstOrDefault(p => p.Key == key)
                ?.Value;

            var grandChildren = child.GetChildren().ToList();
            if (child.Value == null && grandChildren.Count > 0)
            {
                var nestedValue = ConvertSectionToTlJson(grandChildren, existing);
                if (nestedValue != null)
                {
                    SetConfig(target, key, nestedValue);
                    explicitOverrides.Add(key);
                }
                continue;
            }

            if (string.IsNullOrWhiteSpace(child.Value))
            {
                // Empty placeholders such as ${App__AppConfig__foo:-} leave defaults untouched.
                continue;
            }

            var raw = child.Value.Trim();
            if (string.Equals(raw, RemoveSentinel, StringComparison.OrdinalIgnoreCase))
            {
                RemoveConfig(target, key);
                explicitOverrides.Add(key);
                continue;
            }

            if (TryParseOverrideValue(existing, raw, out var parsed))
            {
                SetConfig(target, key, parsed);
                explicitOverrides.Add(key);
            }
            else if (CapabilityDefaults.ContainsKey(key))
            {
                // A malformed explicit permission must never inherit an enabled default.
                RemoveConfig(target, key);
                explicitOverrides.Add(key);
            }
        }
    }

    private static IJSONValue? ConvertSectionToTlJson(List<IConfigurationSection> children, IJSONValue? existing)
    {
        var isArray = children.All(c => int.TryParse(c.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out _));
        if (isArray)
        {
            var existingElem = (existing as TJsonArray)?.Value.FirstOrDefault();
            var items = new TVector<IJSONValue>();
            foreach (var item in children.OrderBy(c => int.Parse(c.Key, CultureInfo.InvariantCulture)))
            {
                var subChildren = item.GetChildren().ToList();
                if (item.Value == null && subChildren.Count > 0)
                {
                    var nested = ConvertSectionToTlJson(subChildren, existingElem);
                    if (nested != null)
                    {
                        items.Add(nested);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(item.Value) &&
                         TryParseOverrideValue(existingElem, item.Value.Trim(), out var elemVal))
                {
                    items.Add(elemVal);
                }
            }

            return new TJsonArray { Value = items };
        }

        var objItems = new TVector<IJSONObjectValue>();
        foreach (var item in children)
        {
            var subChildren = item.GetChildren().ToList();
            if (item.Value == null && subChildren.Count > 0)
            {
                var nested = ConvertSectionToTlJson(subChildren, null);
                if (nested != null)
                {
                    objItems.Add(new TJsonObjectValue { Key = item.Key, Value = nested });
                }
            }
            else if (!string.IsNullOrWhiteSpace(item.Value) &&
                     TryParseOverrideValue(null, item.Value.Trim(), out var fieldVal))
            {
                objItems.Add(new TJsonObjectValue { Key = item.Key, Value = fieldVal });
            }
        }

        return objItems.Count > 0 ? new TJsonObject { Value = objItems } : null;
    }

    private static bool TryParseOverrideValue(IJSONValue? existing, string raw, out IJSONValue result)
    {
        switch (existing)
        {
            case TJsonBool:
                if (TryParseBool(raw, out var b))
                {
                    result = new TJsonBool { Value = b };
                    return true;
                }
                result = null!;
                return false;

            case TJsonNumber:
                if (double.TryParse(raw, NumberStyles.Float | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var num) &&
                    double.IsFinite(num))
                {
                    result = new TJsonNumber { Value = num };
                    return true;
                }
                result = null!;
                return false;

            case TJsonString:
                result = new TJsonString { Value = raw };
                return true;

            case TJsonArray existingArray:
                if (raw.StartsWith('['))
                {
                    if (TryParseJsonString(raw, out var arrVal) && arrVal is TJsonArray)
                    {
                        result = arrVal;
                        return true;
                    }
                    result = null!;
                    return false;
                }
                else
                {
                    var items = new TVector<IJSONValue>();
                    var existingElem = existingArray.Value.FirstOrDefault();
                    foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (existingElem is TJsonNumber &&
                            double.TryParse(part, NumberStyles.Float | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) &&
                            double.IsFinite(n))
                        {
                            items.Add(new TJsonNumber { Value = n });
                        }
                        else
                        {
                            items.Add(new TJsonString { Value = part });
                        }
                    }

                    result = new TJsonArray { Value = items };
                    return true;
                }

            case TJsonObject:
                if (raw.StartsWith('{') && TryParseJsonString(raw, out var objVal) && objVal is TJsonObject)
                {
                    result = objVal;
                    return true;
                }
                result = null!;
                return false;

            default:
                // Unknown / brand-new key: parse JSON arrays/objects, bools, numbers, otherwise string.
                if ((raw.StartsWith('[') || raw.StartsWith('{')) && TryParseJsonString(raw, out var jsonVal))
                {
                    result = jsonVal;
                    return true;
                }
                if (bool.TryParse(raw, out var parsedBool))
                {
                    result = new TJsonBool { Value = parsedBool };
                    return true;
                }
                if (double.TryParse(raw, NumberStyles.Float | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsedNum) &&
                    double.IsFinite(parsedNum))
                {
                    result = new TJsonNumber { Value = parsedNum };
                    return true;
                }
                result = new TJsonString { Value = raw };
                return true;
        }
    }

    private static bool TryParseBool(string raw, out bool value)
    {
        if (bool.TryParse(raw, out value))
        {
            return true;
        }
        if (raw == "1")
        {
            value = true;
            return true;
        }
        if (raw == "0")
        {
            value = false;
            return true;
        }
        value = false;
        return false;
    }

    private static bool TryParseJsonString(string raw, out IJSONValue value)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return TryConvertJsonElement(doc.RootElement, out value);
        }
        catch (JsonException)
        {
            value = null!;
            return false;
        }
    }

    private static bool TryConvertJsonElement(JsonElement element, out IJSONValue value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.True:
                value = new TJsonBool { Value = true };
                return true;
            case JsonValueKind.False:
                value = new TJsonBool { Value = false };
                return true;
            case JsonValueKind.Number:
                if (element.TryGetDouble(out var d) && double.IsFinite(d))
                {
                    value = new TJsonNumber { Value = d };
                    return true;
                }
                value = null!;
                return false;
            case JsonValueKind.String:
                value = new TJsonString { Value = element.GetString() ?? string.Empty };
                return true;
            case JsonValueKind.Array:
            {
                var items = new TVector<IJSONValue>();
                foreach (var item in element.EnumerateArray())
                {
                    if (TryConvertJsonElement(item, out var converted))
                    {
                        items.Add(converted);
                    }
                }
                value = new TJsonArray { Value = items };
                return true;
            }
            case JsonValueKind.Object:
            {
                var props = new TVector<IJSONObjectValue>();
                foreach (var prop in element.EnumerateObject())
                {
                    if (TryConvertJsonElement(prop.Value, out var converted))
                    {
                        props.Add(new TJsonObjectValue { Key = prop.Name, Value = converted });
                    }
                }
                value = new TJsonObject { Value = props };
                return true;
            }
            case JsonValueKind.Null:
                value = new TJsonNull();
                return true;
            default:
                value = null!;
                return false;
        }
    }

    private static void RemoveConfig(TJsonObject target, string key)
    {
        var oldValue = target.Value.FirstOrDefault(p => p.Key == key);
        if (oldValue != null)
        {
            target.Value.Remove(oldValue);
        }
    }

    private static void SetConfig(TJsonObject target, string key, IJSONValue value)
    {
        var oldValue = target.Value.FirstOrDefault(p => p.Key == key);
        if (oldValue != null)
        {
            target.Value.Remove(oldValue);
        }
        target.Value.Add(new TJsonObjectValue
        {
            Key = key,
            Value = value
        });
    }
}
