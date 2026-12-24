using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Profile;
using MyTelegram.Messenger.Services.StarsSubscriptions;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Help;

/// <summary>
/// Returns suggestions and PSA/MTProxy sponsored peers from MongoDB; see <a href="https://corefork.telegram.org/api/config#suggestions">suggestions</a>.
/// </summary>
internal sealed class GetPromoDataHandler : RpcResultObjectHandler<MyTelegram.Schema.Help.RequestGetPromoData, MyTelegram.Schema.Help.IPromoData>
{
    private readonly IMongoDatabase _database;
    private readonly IChatConverterService _chatConverterService;
    private readonly IDismissedSuggestionAppService _dismissedSuggestionAppService;
    private readonly IStarsSubscriptionSuggestionService _starsSubscriptionSuggestionService;
    private readonly IUserAppService _userAppService;

    public GetPromoDataHandler(IMongoDatabase database,
        IChatConverterService chatConverterService,
        IDismissedSuggestionAppService dismissedSuggestionAppService,
        IStarsSubscriptionSuggestionService starsSubscriptionSuggestionService,
        IUserAppService userAppService)
    {
        _database = database;
        _chatConverterService = chatConverterService;
        _dismissedSuggestionAppService = dismissedSuggestionAppService;
        _starsSubscriptionSuggestionService = starsSubscriptionSuggestionService;
        _userAppService = userAppService;
    }

    protected override async Task<IPromoData> HandleCoreAsync(IRequestInput input, RequestGetPromoData obj)
    {
        var config = await PromoDataConfig.LoadAsync(_database);
        var dismissed = await _dismissedSuggestionAppService.GetDismissedAsync(input.UserId);
        var pending = config?.GetValue("PendingSuggestions", new BsonArray()).AsBsonArray
            .Select(value => value.AsString)
            .Where(value => value != BirthdayHelper.BirthdayContactsTodaySuggestion && !dismissed.Contains(value))
            .Distinct().ToList() ?? [];

        if (await _starsSubscriptionSuggestionService.IsLowBalancePendingAsync(input.UserId) &&
            !dismissed.Contains(StarsSubscriptionSuggestionService.LowBalanceSuggestion) &&
            !pending.Contains(StarsSubscriptionSuggestionService.LowBalanceSuggestion))
        {
            pending.Add(StarsSubscriptionSuggestionService.LowBalanceSuggestion);
        }

        var selfUser = await _userAppService.GetAsync((long?)input.UserId);
        if (selfUser != null && !selfUser.Bot && selfUser.Birthday == null &&
            !dismissed.Contains(BirthdayHelper.BirthdaySetupSuggestion) &&
            !pending.Contains(BirthdayHelper.BirthdaySetupSuggestion))
        {
            pending.Add(BirthdayHelper.BirthdaySetupSuggestion);
        }

        var custom = config?.GetValue("CustomPendingSuggestion", BsonNull.Value);
        TPendingSuggestion? customSuggestion = null;
        if (custom is BsonDocument customDoc &&
            customDoc.GetValue("Suggestion", "").AsString is { Length: > 0 } suggestion &&
            !dismissed.Contains(suggestion))
        {
            customSuggestion = new TPendingSuggestion
            {
                Suggestion = suggestion,
                Title = ReadText(customDoc.GetValue("Title", BsonNull.Value)),
                Description = ReadText(customDoc.GetValue("Description", BsonNull.Value)),
                Url = customDoc.GetValue("Url", "").AsString
            };
        }

        var expiresSeconds = Math.Max(60, config?.GetValue("ExpiresSeconds", 3600).ToInt32() ?? 3600);
        var expires = DateTime.UtcNow.AddSeconds(expiresSeconds).ToTimestamp();
        var invertedDismissed = dismissed.Where(value => value == BirthdayHelper.BirthdayContactsTodaySuggestion).ToList();
        var result = new TPromoData
        {
            Expires = expires,
            PendingSuggestions = [.. pending],
            DismissedSuggestions = [.. invertedDismissed],
            CustomPendingSuggestion = customSuggestion,
            Chats = new TVector<IChat>(),
            Users = new TVector<IUser>()
        };

        if (config?.GetValue("Enabled", false).ToBoolean() == true)
        {
            var username = config.GetValue("ChannelUsername", "").AsString.Trim().TrimStart('@');
            var channelId = config.GetValue("ChannelId", 0L).ToInt64();
            if (channelId == 0 && username.Length > 0)
            {
                var channel = await _database.GetCollection<BsonDocument>("eventflow-channelreadmodel")
                    .Find(Builders<BsonDocument>.Filter.Eq("UserName", username)).FirstOrDefaultAsync();
                channelId = channel?.GetValue("ChannelId", 0L).ToInt64() ?? 0;
            }

            var proxy = config.GetValue("Proxy", false).ToBoolean();
            var psaType = config.GetValue("PsaType", "").AsString;
            if (channelId > 0 && (proxy || (psaType.Length > 0 && config.GetValue("PsaMessage", "").AsString.Length > 0)) &&
                !await IsPromoDismissedAsync(input.UserId, channelId, proxy ? string.Empty : psaType))
            {
                result.Peer = new TPeerChannel { ChannelId = channelId };
                result.Proxy = proxy;
                if (!proxy)
                {
                    result.PsaType = psaType;
                    result.PsaMessage = config.GetValue("PsaMessage", "").AsString;
                }
                result.Chats.Add(await _chatConverterService.GetChannelAsync(input, channelId, false, false));
            }
        }

        return result.Peer != null || pending.Count > 0 || invertedDismissed.Count > 0 || customSuggestion != null
            ? result
            : new TPromoDataEmpty { Expires = expires };
    }

    private static TTextWithEntities ReadText(BsonValue value)
    {
        var doc = value as BsonDocument;
        return new TTextWithEntities
        {
            Text = doc?.GetValue("Text", "").AsString ?? (value.IsString ? value.AsString : string.Empty),
            Entities = doc?.GetValue("EntitiesBytes", BsonNull.Value) is BsonBinaryData entities
                ? BotVerificationDocument.ReadEntities(entities.Bytes)
                : new TVector<IMessageEntity>()
        };
    }

    private async Task<bool> IsPromoDismissedAsync(long userId, long channelId, string psaType)
    {
        var collection = _database.GetCollection<PromoDataDismissalDocument>(HidePromoDataHandler.CollectionName);
        var f = Builders<PromoDataDismissalDocument>.Filter;
        var filter = f.And(f.Eq(x => x.UserId, userId), f.In(x => x.PeerId, new[] { channelId, 0L }),
            f.In(x => x.PsaType, new[] { psaType, string.Empty }));
        return await collection.Find(filter).AnyAsync();
    }
}

internal static class PromoDataConfig
{
    public const string CollectionName = "promo_data_config";

    public static Task<BsonDocument?> LoadAsync(IMongoDatabase database) =>
        database.GetCollection<BsonDocument>(CollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("_id", "global")).FirstOrDefaultAsync();
}
