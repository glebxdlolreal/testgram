using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.Localization;
using MyTelegram.Messenger.Services.Profile;
using MyTelegram.Messenger.Services.StarsSubscriptions;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Help;

/// <summary>
/// Returns a set of useful suggestions and PSA/MTProxy sponsored peers, see <a href="https://corefork.telegram.org/api/config#suggestions">here »</a> for more info.
/// <para><c>See <a href="https://corefork.telegram.org/method/help.getPromoData"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetPromoDataHandler : RpcResultObjectHandler<MyTelegram.Schema.Help.RequestGetPromoData, MyTelegram.Schema.Help.IPromoData>
{
    private readonly IMongoDatabase _database;
    private readonly IChatConverterService _chatConverterService;
    private readonly IDismissedSuggestionAppService _dismissedSuggestionAppService;
    private readonly IAppConfigHelper _appConfigHelper;
    private readonly IUserLanguageResolver _userLanguageResolver;
    private readonly IStarsSubscriptionSuggestionService _starsSubscriptionSuggestionService;
    private readonly IUserAppService _userAppService;
    private readonly IOptionsMonitor<HelpPromoOptions>? _promoOptions;

    public GetPromoDataHandler(IMongoDatabase database,
        IChatConverterService chatConverterService,
        IDismissedSuggestionAppService dismissedSuggestionAppService,
        IAppConfigHelper appConfigHelper,
        IUserLanguageResolver userLanguageResolver,
        IStarsSubscriptionSuggestionService starsSubscriptionSuggestionService,
        IUserAppService userAppService,
        IOptionsMonitor<HelpPromoOptions>? promoOptions = null)
    {
        _starsSubscriptionSuggestionService = starsSubscriptionSuggestionService;
        _database = database;
        _chatConverterService = chatConverterService;
        _dismissedSuggestionAppService = dismissedSuggestionAppService;
        _appConfigHelper = appConfigHelper;
        _userLanguageResolver = userLanguageResolver;
        _userAppService = userAppService;
        _promoOptions = promoOptions;
    }

    protected override async Task<IPromoData> HandleCoreAsync(IRequestInput input, RequestGetPromoData obj)
    {
        // Suggestions the user already dismissed via help.dismissSuggestion must not be offered
        // again. See https://corefork.telegram.org/api/config#suggestions
        var configuredSuggestions = _appConfigHelper.GetStringListValue("pending_suggestions");
        var dismissedSuggestions = await _dismissedSuggestionAppService.GetDismissedAsync(input.UserId);
        var pendingSuggestions = configuredSuggestions.Where(p => !dismissedSuggestions.Contains(p)).ToList();
        if (await _starsSubscriptionSuggestionService.IsLowBalancePendingAsync(input.UserId))
        {
            pendingSuggestions.Add(StarsSubscriptionSuggestionService.LowBalanceSuggestion);
        }

        var selfUser = await _userAppService.GetAsync((long?)input.UserId);
        if (selfUser != null && !selfUser.Bot && selfUser.Birthday == null &&
            !dismissedSuggestions.Contains(BirthdayHelper.BirthdaySetupSuggestion) &&
            !pendingSuggestions.Contains(BirthdayHelper.BirthdaySetupSuggestion))
        {
            pendingSuggestions.Add(BirthdayHelper.BirthdaySetupSuggestion);
        }

        if (dismissedSuggestions.Contains(BirthdayHelper.BirthdayContactsTodaySuggestion) &&
            !pendingSuggestions.Contains(BirthdayHelper.BirthdayContactsTodaySuggestion))
        {
            pendingSuggestions.Add(BirthdayHelper.BirthdayContactsTodaySuggestion);
        }

        var promoCfg = _promoOptions?.CurrentValue;
        var expiresSeconds = Math.Max(60, promoCfg?.ExpiresSeconds ?? 3600);
        var expires = DateTime.UtcNow.AddSeconds(expiresSeconds).ToTimestamp();

        var promoUsername = promoCfg is { Enabled: true }
            ? promoCfg.ChannelUsername?.Trim().TrimStart('@')
            : null;

        BsonDocument? channelDoc = null;
        if (!string.IsNullOrWhiteSpace(promoUsername))
        {
            var collection = _database.GetCollection<BsonDocument>("eventflow-channelreadmodel");
            var filter = Builders<BsonDocument>.Filter.Eq("UserName", promoUsername);
            channelDoc = await collection.Find(filter).FirstOrDefaultAsync();
        }

        var psaType = string.IsNullOrWhiteSpace(promoCfg?.PsaType) ? "premium_last_day" : promoCfg!.PsaType;
        var channelId = channelDoc != null && channelDoc.Contains("ChannelId")
            ? channelDoc["ChannelId"].ToInt64()
            : 0L;

        // Check whether this user already hid the PSA/promo via help.hidePromoData.
        var isDismissed = channelId > 0 && await IsPromoDismissedAsync(input.UserId, channelId, psaType);

        if (channelDoc == null || channelId <= 0 || isDismissed)
        {
            // No active PSA channel: promoDataEmpty would drop the suggestions, so they travel on their own.
            if (pendingSuggestions.Count > 0 || dismissedSuggestions.Count > 0)
            {
                return new TPromoData
                {
                    Expires = expires,
                    Chats = new TVector<IChat>(),
                    Users = new TVector<IUser>(),
                    PendingSuggestions = [.. pendingSuggestions],
                    DismissedSuggestions = [.. dismissedSuggestions]
                };
            }

            return new TPromoDataEmpty
            {
                Expires = expires
            };
        }

        var channelObj = await _chatConverterService.GetChannelAsync(input, channelId, false, false, input.Layer);

        // The PSA text is rendered by the client as-is, so it has to be written in the language the
        // caller's client reported at initConnection.
        var language = await _userLanguageResolver.GetLanguageAsync(input.UserId);
        var psaMessage = !string.IsNullOrWhiteSpace(promoCfg?.PsaMessage)
            ? promoCfg!.PsaMessage
            : ServerTexts.PremiumLastDayPsa(language);

        return new TPromoData
        {
            Expires = expires,
            Peer = new TPeerChannel { ChannelId = channelId },
            PsaType = psaType,
            PsaMessage = psaMessage,
            Chats = new TVector<IChat> { channelObj },
            Users = new TVector<IUser>(),
            PendingSuggestions = [.. pendingSuggestions],
            DismissedSuggestions = [.. dismissedSuggestions]
        };
    }

    private async Task<bool> IsPromoDismissedAsync(long userId, long channelId, string psaType)
    {
        var collection = _database.GetCollection<PromoDataDismissalDocument>(HidePromoDataHandler.CollectionName);
        var f = Builders<PromoDataDismissalDocument>.Filter;
        var filter = f.And(
            f.Eq(x => x.UserId, userId),
            f.In(x => x.PeerId, new[] { channelId, 0L }),
            f.In(x => x.PsaType, new[] { psaType, string.Empty }));

        return await collection.Find(filter).AnyAsync();
    }
}
