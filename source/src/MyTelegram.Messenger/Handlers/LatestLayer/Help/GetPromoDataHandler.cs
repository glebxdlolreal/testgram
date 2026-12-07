using MongoDB.Bson;
using MongoDB.Driver;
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

    public GetPromoDataHandler(IMongoDatabase database,
        IChatConverterService chatConverterService,
        IDismissedSuggestionAppService dismissedSuggestionAppService,
        IAppConfigHelper appConfigHelper,
        IUserLanguageResolver userLanguageResolver,
        IStarsSubscriptionSuggestionService starsSubscriptionSuggestionService,
        IUserAppService userAppService)
    {
        _starsSubscriptionSuggestionService = starsSubscriptionSuggestionService;
        _database = database;
        _chatConverterService = chatConverterService;
        _dismissedSuggestionAppService = dismissedSuggestionAppService;
        _appConfigHelper = appConfigHelper;
        _userLanguageResolver = userLanguageResolver;
        _userAppService = userAppService;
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

        // Get xiegram channel by username from MongoDB
        var collection = _database.GetCollection<BsonDocument>("eventflow-channelreadmodel");
        var filter = Builders<BsonDocument>.Filter.Eq("UserName", "xiegram");
        var channelDoc = await collection.Find(filter).FirstOrDefaultAsync();

        if (channelDoc == null)
        {
            // No PSA channel: promoDataEmpty would drop the suggestions, so they travel on their own.
            if (pendingSuggestions.Count > 0 || dismissedSuggestions.Count > 0)
            {
                return new TPromoData
                {
                    Expires = DateTime.UtcNow.AddHours(1).ToTimestamp(),
                    Chats = new TVector<IChat>(),
                    Users = new TVector<IUser>(),
                    PendingSuggestions = [.. pendingSuggestions],
                    DismissedSuggestions = [.. dismissedSuggestions]
                };
            }

            return new TPromoDataEmpty
            {
                Expires = int.MaxValue
            };
        }

        var channelId = channelDoc["ChannelId"].AsInt64;
        var channelObj = await _chatConverterService.GetChannelAsync(input, channelId, false, false, input.Layer);

        // The PSA text is rendered by the client as-is, so it has to be written in the language the
        // caller's client reported at initConnection.
        var language = await _userLanguageResolver.GetLanguageAsync(input.UserId);

        return new TPromoData
        {
            Expires = DateTime.UtcNow.AddHours(1).ToTimestamp(),
            Peer = new TPeerChannel { ChannelId = channelId },
            PsaType = "premium_last_day",
            PsaMessage = ServerTexts.PremiumLastDayPsa(language),
            Chats = new TVector<IChat> { channelObj },
            Users = new TVector<IUser>(),
            PendingSuggestions = [.. pendingSuggestions],
            DismissedSuggestions = [.. dismissedSuggestions]
        };
    }
}
