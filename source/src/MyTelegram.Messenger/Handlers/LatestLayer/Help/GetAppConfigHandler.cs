using MyTelegram.Messenger.Services.Emoji;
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
    IStarsSubscriptionSuggestionService starsSubscriptionSuggestionService)
    : RpcResultObjectHandler<Schema.Help.RequestGetAppConfig, Schema.Help.IAppConfig>
{
    private const string PremiumPurchaseBlockedKey = "premium_purchase_blocked";
    private const string GiveawayGiftsPurchaseAvailableKey = "giveaway_gifts_purchase_available";
    private const int PremiumPurchaseBlockedHashSalt = 0x50524d42;
    private const string StarsPurchaseBlockedKey = "stars_purchase_blocked";
    private const int StarsPurchaseBlockedHashSalt = 0x53545242;
    private const string PendingSuggestionsKey = "pending_suggestions";
    private const int StarsSubscriptionLowBalanceHashSalt = 0x5353424c;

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

        // pending_suggestions gains STARS_SUBSCRIPTION_LOW_BALANCE for an account whose balance cannot
        // renew a subscription that is about to end. See https://corefork.telegram.org/api/subscriptions#managing-subscriptions
        if (await starsSubscriptionSuggestionService.IsLowBalancePendingAsync(input.UserId) && config is TJsonObject suggestionsObject)
        {
            var shared = suggestionsObject.Value
                .OfType<TJsonObjectValue>()
                .FirstOrDefault(p => p.Key == PendingSuggestionsKey)?.Value as TJsonArray;
            var items = new TVector<IJSONValue>(shared?.Value ?? []);
            items.Add(new TJsonString { Value = StarsSubscriptionSuggestionService.LowBalanceSuggestion });

            config = new TJsonObject
            {
                Value = new TVector<IJSONObjectValue>(suggestionsObject.Value
                    .Where(p => p is not TJsonObjectValue { Key: PendingSuggestionsKey })
                    .Append(new TJsonObjectValue { Key = PendingSuggestionsKey, Value = new TJsonArray { Value = items } }))
            };

            hash = unchecked(hash * 31 + StarsSubscriptionLowBalanceHashSalt);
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
