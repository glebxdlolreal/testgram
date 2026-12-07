using MyTelegram.Messenger.Services.Emoji;
using MyTelegram.Messenger.Services.Profile;
using MyTelegram.Messenger.Services.Transcription;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.StarsSubscriptions;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Help;
/// <summary>
/// Get app-specific configuration, see <a href="https://corefork.telegram.org/api/config#client-configuration">client configuration</a> for more info on the result.
/// <para><c>See <a href="https://corefork.telegram.org/method/help.getAppConfig"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class GetAppConfigHandler(
    IAppConfigHelper appConfigHelper,
    IEmojiSoundAppConfigBuilder emojiSoundAppConfigBuilder,
    ITranscriptionAppConfigBuilder transcriptionAppConfigBuilder,
    IPremiumPurchaseGate premiumPurchaseGate,
    MyTelegram.Messenger.Services.Payments.IStarsPurchaseGate starsPurchaseGate,
    IStarsSubscriptionSuggestionService starsSubscriptionSuggestionService,
    IUserAppService userAppService,
    IDismissedSuggestionAppService dismissedSuggestionAppService,
    IFactCheckService factCheckService)
    : RpcResultObjectHandler<Schema.Help.RequestGetAppConfig, Schema.Help.IAppConfig>
{
    private const string PremiumPurchaseBlockedKey = "premium_purchase_blocked";
    private const string GiveawayGiftsPurchaseAvailableKey = "giveaway_gifts_purchase_available";
    private const int PremiumPurchaseBlockedHashSalt = 0x50524d42;
    private const string StarsPurchaseBlockedKey = "stars_purchase_blocked";
    private const int StarsPurchaseBlockedHashSalt = 0x53545242;
    private const string PendingSuggestionsKey = "pending_suggestions";
    private const string DismissedSuggestionsKey = "dismissed_suggestions";
    private const string CanEditFactcheckKey = "can_edit_factcheck";
    private const int StarsSubscriptionLowBalanceHashSalt = 0x5353424c;
    private const int BirthdaySetupHashSalt = 0x42445354;
    private const int BirthdayContactsTodayHashSalt = 0x42444354;
    private const int DismissedSuggestionsHashSalt = 0x44534d53;
    private const int CanEditFactcheckHashSalt = 0x46434544;

    protected override async Task<Schema.Help.IAppConfig> HandleCoreAsync(IRequestInput input,
        Schema.Help.RequestGetAppConfig obj)
    {
        var config = appConfigHelper.GetAppConfig();
        var hash = appConfigHelper.GetAppConfigHash();

        // emojies_sounds is the one key that cannot be part of the shared configuration: it carries
        // per-session document access hashes, so it is built for this caller and folded into the hash -
        // a client that re-logs in must not be told notModified while holding hashes minted for the
        // previous authorization. See https://corefork.telegram.org/api/animated-emojis#emojis-with-sounds
        var sounds = await emojiSoundAppConfigBuilder.BuildAsync(input);
        if (sounds != null && config is TJsonObject jsonObject)
        {
            // A new object: the helper hands out one shared instance to every caller, and mutating it
            // would leak this session's access hashes into everybody else's configuration.
            config = new TJsonObject
            {
                Value = new TVector<IJSONObjectValue>(jsonObject.Value.Append(sounds.Value))
            };

            hash = unchecked(hash * 31 + sounds.Hash);
        }

        // transcribe_audio_trial_cooldown_until is per account for the same reason, and appears only while
        // that account's free transcription quota is actually spent - so the hash does not move for the
        // callers who have tries left. See https://corefork.telegram.org/api/transcribe
        var transcription = await transcriptionAppConfigBuilder.BuildAsync(input.UserId);
        if (transcription != null && config is TJsonObject configObject)
        {
            config = new TJsonObject
            {
                Value = new TVector<IJSONObjectValue>(configObject.Value.Append(transcription.Value))
            };

            hash = unchecked(hash * 31 + transcription.Hash);
        }

        // premium_purchase_blocked is per account: the shared configuration always carries an explicit
        // false (tdlib and tdesktop both treat a missing key as blocked), and an account Premium is off
        // sale for gets true in its place. Clients then hide every Premium purchase and gift entry
        // point. See https://corefork.telegram.org/api/config#premium-purchase-blocked
        if (input.UserId != 0 && await premiumPurchaseGate.IsBlockedAsync(input.UserId) && config is TJsonObject sharedObject)
        {
            config = new TJsonObject
            {
                Value = new TVector<IJSONObjectValue>(sharedObject.Value
                    .Where(p => p is not TJsonObjectValue { Key: PremiumPurchaseBlockedKey or GiveawayGiftsPurchaseAvailableKey })
                    .Append(new TJsonObjectValue { Key = PremiumPurchaseBlockedKey, Value = new TJsonBool { Value = true } })
                    .Append(new TJsonObjectValue { Key = GiveawayGiftsPurchaseAvailableKey, Value = new TJsonBool { Value = false } }))
            };

            hash = unchecked(hash * 31 + PremiumPurchaseBlockedHashSalt);
        }

        // stars_purchase_blocked likewise: an explicit false for everyone, true for an account Stars are
        // off sale for, so its clients hide buying them.
        if (input.UserId != 0 && await starsPurchaseGate.IsBlockedAsync(input.UserId) && config is TJsonObject starsObject)
        {
            config = new TJsonObject
            {
                Value = new TVector<IJSONObjectValue>(starsObject.Value
                    .Where(p => p is not TJsonObjectValue { Key: StarsPurchaseBlockedKey })
                    .Append(new TJsonObjectValue { Key = StarsPurchaseBlockedKey, Value = new TJsonBool { Value = true } }))
            };

            hash = unchecked(hash * 31 + StarsPurchaseBlockedHashSalt);
        }

        // Per-account pending_suggestions:
        // - STARS_SUBSCRIPTION_LOW_BALANCE when star balance cannot renew an expiring subscription
        // - BIRTHDAY_SETUP when the user has not set a birthday and has not dismissed the suggestion
        // - BIRTHDAY_CONTACTS_TODAY (inverted suggestion) when dismissed by the user or auto-dismissed
        //   after gifting Premium to a birthday contact. See https://corefork.telegram.org/api/profile#birthday
        if (input.UserId != 0 && config is TJsonObject suggestionsObject)
        {
            var extraSuggestions = new List<string>();
            if (await starsSubscriptionSuggestionService.IsLowBalancePendingAsync(input.UserId))
            {
                extraSuggestions.Add(StarsSubscriptionSuggestionService.LowBalanceSuggestion);
                hash = unchecked(hash * 31 + StarsSubscriptionLowBalanceHashSalt);
            }

            var dismissed = await dismissedSuggestionAppService.GetDismissedAsync(input.UserId) ?? [];
            var selfUser = await userAppService.GetAsync((long?)input.UserId);
            if (selfUser != null && !selfUser.Bot && selfUser.Birthday == null &&
                !dismissed.Contains(BirthdayHelper.BirthdaySetupSuggestion))
            {
                extraSuggestions.Add(BirthdayHelper.BirthdaySetupSuggestion);
                hash = unchecked(hash * 31 + BirthdaySetupHashSalt);
            }

            if (dismissed.Contains(BirthdayHelper.BirthdayContactsTodaySuggestion))
            {
                extraSuggestions.Add(BirthdayHelper.BirthdayContactsTodaySuggestion);
                hash = unchecked(hash * 31 + BirthdayContactsTodayHashSalt);
            }

            if (extraSuggestions.Count > 0 || dismissed.Count > 0)
            {
                var updatedValues = suggestionsObject.Value.AsEnumerable();

                if (extraSuggestions.Count > 0)
                {
                    var shared = suggestionsObject.Value
                        .OfType<TJsonObjectValue>()
                        .FirstOrDefault(p => p.Key == PendingSuggestionsKey)?.Value as TJsonArray;
                    var items = new TVector<IJSONValue>(shared?.Value ?? []);
                    foreach (var s in extraSuggestions)
                    {
                        items.Add(new TJsonString { Value = s });
                    }

                    updatedValues = updatedValues
                        .Where(p => p is not TJsonObjectValue { Key: PendingSuggestionsKey })
                        .Append(new TJsonObjectValue { Key = PendingSuggestionsKey, Value = new TJsonArray { Value = items } });
                }

                if (dismissed.Count > 0)
                {
                    var sharedDismissed = suggestionsObject.Value
                        .OfType<TJsonObjectValue>()
                        .FirstOrDefault(p => p.Key == DismissedSuggestionsKey)?.Value as TJsonArray;
                    var dismissedSet = new HashSet<string>(
                        (sharedDismissed?.Value ?? []).OfType<TJsonString>().Select(p => p.Value),
                        StringComparer.Ordinal);
                    foreach (var s in dismissed)
                    {
                        dismissedSet.Add(s);
                    }

                    var sortedDismissed = dismissedSet.OrderBy(p => p, StringComparer.Ordinal).ToList();
                    var dismissedItems = new TVector<IJSONValue>(
                        sortedDismissed.Select(s => (IJSONValue)new TJsonString { Value = s }));
                    updatedValues = updatedValues
                        .Where(p => p is not TJsonObjectValue { Key: DismissedSuggestionsKey })
                        .Append(new TJsonObjectValue { Key = DismissedSuggestionsKey, Value = new TJsonArray { Value = dismissedItems } });

                    hash = unchecked(hash * 31 + DismissedSuggestionsHashSalt);
                    foreach (var s in sortedDismissed)
                    {
                        foreach (var ch in s)
                        {
                            hash = unchecked(hash * 31 + ch);
                        }
                    }
                }

                config = new TJsonObject
                {
                    Value = new TVector<IJSONObjectValue>(updatedValues)
                };
            }
        }

        // Per-account can_edit_factcheck: shared config always carries false; independent
        // fact-checkers get true and fold a dedicated salt into the hash so granting or revoking
        // eligibility invalidates client caches. See https://corefork.telegram.org/api/factcheck
        if (input.UserId != 0 &&
            !(input.UserId is >= MyTelegramConsts.BotUserInitId and <= MyTelegramConsts.ChatIdInitId) &&
            await factCheckService.CanEditFactCheckAsync(input.UserId) &&
            config is TJsonObject factCheckObject)
        {
            config = new TJsonObject
            {
                Value = new TVector<IJSONObjectValue>(factCheckObject.Value
                    .Where(p => p is not TJsonObjectValue { Key: CanEditFactcheckKey })
                    .Append(new TJsonObjectValue { Key = CanEditFactcheckKey, Value = new TJsonBool { Value = true } }))
            };

            hash = unchecked(hash * 31 + CanEditFactcheckHashSalt);
        }

        if (obj.Hash == hash)
        {
            return new TAppConfigNotModified();
        }

        return new TAppConfig
        {
            Config = config,
            Hash = hash
        };
    }
}
