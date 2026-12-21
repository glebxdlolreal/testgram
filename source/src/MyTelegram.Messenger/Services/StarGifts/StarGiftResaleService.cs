using MongoDB.Driver;
using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Services.StarGifts;

public interface IStarGiftResaleService
{
    Task<IResaleStarGifts> SearchAsync(IRequestInput input, RequestGetResaleStarGiftsMerged obj, bool forCraft = false, bool merged = true);
}

public sealed class StarGiftResaleService(IMongoDatabase mongoDatabase, IUserConverterService userConverterService,
    IChatConverterService chatConverterService, IAppConfigHelper appConfigHelper) : IStarGiftResaleService, ITransientDependency
{
    internal static FilterDefinition<UniqueStarGiftDocument> Listings(IEnumerable<long> ids, bool starsOnly = false, bool tonOnly = false)
    {
        var f = Builders<UniqueStarGiftDocument>.Filter;
        var stars = f.Gt(d => d.ResellStars, 0L) & f.Ne(d => d.ResaleTonOnly, true);
        var ton = f.Gt(d => d.ResellTon, 0L);
        return f.In(d => d.GiftId, ids) & f.Ne(d => d.Burned, true) &
            (starsOnly ? stars : tonOnly ? ton : stars | ton);
    }

    public async Task<IResaleStarGifts> SearchAsync(IRequestInput input, RequestGetResaleStarGiftsMerged obj, bool forCraft = false, bool merged = true)
    {
        var ids = obj.GiftIds.Distinct().Order().ToArray();
        var limitIds = merged ? appConfigHelper.GetInt32Value("stargifts_merged_resale_collections_limit", 5) : 1;
        if (ids.Length == 0 || ids.Length > limitIds || ids.Contains(0L) || obj.SortByNum && obj.SortByPrice)
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();

        var types = await mongoDatabase.GetCollection<StarGiftDocument>("star-gifts")
            .Find(Builders<StarGiftDocument>.Filter.In(d => d.GiftId, ids)).SortBy(d => d.GiftId).ToListAsync();
        if (types.Count != ids.Length) RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();

        // Android's merged market sends only stars_only when the wallet is unavailable, even when both
        // sources are configured as default. Keep local TON lots visible for browsing.
        // When both flags are set they select the union of the two sources.
        // The single-collection RPC has an explicit Stars filter, including on Layer 224.
        var includeTonByDefault = merged && obj.StarsOnly && !obj.TonOnly && !forCraft &&
            !appConfigHelper.GetBoolValue("wallet_available", false) &&
            appConfigHelper.GetStringValue("stargifts_ton_resale", "") == "default";
        var tonOnly = obj.TonOnly && !obj.StarsOnly;
        var filter = Listings(ids, obj.StarsOnly && !obj.TonOnly && !includeTonByDefault, tonOnly);
        var query = obj.Query?.Trim();
        var candidates = await mongoDatabase.GetCollection<UniqueStarGiftDocument>("unique-star-gifts").Find(filter).ToListAsync();
        var includeAttributes = obj.AttributesHash.HasValue && string.IsNullOrEmpty(obj.Offset);
        var entries = includeAttributes || forCraft ? await UpgradeAttributeHelper.LoadAsync(mongoDatabase, ids) : null;
        if (forCraft) await UpgradeAttributeHelper.ApplyCraftAvailabilityAsync(mongoDatabase, candidates, entries);
        var listed = candidates
            .Where(d => !forCraft || UniqueStarGiftHelper.CanCraftAt(d).HasValue)
            .Where(d => string.IsNullOrEmpty(query) || d.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                d.Slug.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                d.Attributes.Any(a => a.Name.Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();

        // Counters describe every listing of the type, regardless of the attribute filter and page.
        TVector<IStarGiftAttributeCounter>? counters = null;
        if (string.IsNullOrEmpty(obj.Offset))
        {
            counters = new TVector<IStarGiftAttributeCounter>();
            foreach (var g in listed.SelectMany(d => d.Attributes.Select(AttributeId).Where(a => a != null)).GroupBy(Key))
            {
                counters.Add(new TStarGiftAttributeCounter { Attribute = g.First()!, Count = g.Count() });
            }
        }

        var matching = listed;
        if (obj.Attributes is { Count: > 0 })
        {
            var models = ids.Length > 1 ? [] : obj.Attributes.OfType<TStarGiftAttributeIdModel>().Select(a => a.DocumentId).ToHashSet();
            var patterns = obj.Attributes.OfType<TStarGiftAttributeIdPattern>().Select(a => a.DocumentId).ToHashSet();
            var backdrops = obj.Attributes.OfType<TStarGiftAttributeIdBackdrop>().Select(a => a.BackdropId).ToHashSet();
            matching = listed.Where(d =>
                (models.Count == 0 || d.Attributes.Any(a => a.Type == "model" && a.DocumentId is { } id && models.Contains(id))) &&
                (patterns.Count == 0 || d.Attributes.Any(a => a.Type == "pattern" && a.DocumentId is { } id && patterns.Contains(id))) &&
                (backdrops.Count == 0 || d.Attributes.Any(a => a.Type == "backdrop" && a.BackdropId is { } id && backdrops.Contains(id))))
                .ToList();
        }

        // Default order: most recently (re)priced first.
        // Keep Stars and nanotons in separate price groups when both currencies are requested.
        long Price(UniqueStarGiftDocument d) => tonOnly || d.ResaleTonOnly || d.ResellStars <= 0 ? d.ResellTon : d.ResellStars;
        var ordered = obj.SortByPrice
            ? matching.OrderBy(d => !tonOnly && (d.ResaleTonOnly || d.ResellStars <= 0))
                .ThenBy(d => obj.SortDesc ? -Price(d) : Price(d)).ThenBy(d => d.Num)
            : obj.SortByNum
                ? matching.OrderBy(d => obj.SortDesc ? -(long)d.Num : d.Num)
                : obj.SortDesc ? matching.OrderBy(d => d.ResaleListedAt).ThenBy(d => d.Date)
                    : matching.OrderByDescending(d => d.ResaleListedAt).ThenByDescending(d => d.Date);

        var skip = int.TryParse(obj.Offset, out var parsed) && parsed > 0 ? parsed : 0;
        var limit = obj.Limit > 0 ? Math.Min(obj.Limit, 100) : 30;
        var page = ordered.ThenBy(d => d.UniqueId).ThenBy(d => d.Id).Skip(skip).Take(limit).ToList();

        // The attribute catalogue is returned only when asked for (attributes_hash set) and changed.
        TVector<IStarGiftAttribute>? attributes = null;
        long? attributesHash = null;
        if (!forCraft) await UpgradeAttributeHelper.ApplyCraftAvailabilityAsync(mongoDatabase, page, entries);
        if (includeAttributes)
        {
            var all = new TVector<IStarGiftAttribute>(types.SelectMany(t => UpgradeAttributeHelper.Build(t, entries!))
                .DistinctBy(a => Key(AttributeId(a))));
            var hash = VectorHashHelper.ComputeHash(all.SelectMany(a =>
            {
                var (kind, id) = Key(AttributeId(a));
                return new long[] { kind, id, StarGiftCollectionHelper.StableStringHash(Convert.ToBase64String(a.ToBytes()!)) };
            }));
            if (hash == 0) hash = 1;
            if (obj.AttributesHash.Value != hash)
            {
                attributes = all;
                attributesHash = hash;
            }
        }

        var userIds = page.SelectMany(d => new[] { d.OwnerUserId, d.OriginalDetailsDropped ? 0 : d.OriginalRecipientUserId,
            d.NameHidden || d.OriginalDetailsDropped ? 0 : d.FromUserId }).Where(id => id > 0).Distinct().ToList();
        var channelIds = page.Where(d => d.OwnerChannelId > 0).Select(d => d.OwnerChannelId).Distinct().ToList();
        var users = userIds.Count > 0 ? await userConverterService.GetUserListAsync(input, userIds) : [];
        var chats = channelIds.Count > 0 ? await chatConverterService.GetChannelListAsync(input, channelIds) : [];

        return new TResaleStarGifts
        {
            Count = matching.Count,
            Gifts = new TVector<IStarGift>(page.Select(d => (IStarGift)UniqueStarGiftHelper.ToTl(d, appConfigHelper: appConfigHelper))),
            NextOffset = skip + page.Count < matching.Count ? (skip + page.Count).ToString() : null,
            Attributes = attributes,
            AttributesHash = attributesHash,
            Counters = counters,
            Chats = new TVector<IChat>(chats.Cast<IChat>()),
            Users = new TVector<IUser>(users.Cast<IUser>()),
        };
    }

    private static IStarGiftAttributeId? AttributeId(UniqueGiftAttribute a) => a.Type switch
    {
        "model" when a.DocumentId.HasValue => new TStarGiftAttributeIdModel { DocumentId = a.DocumentId.Value },
        "pattern" when a.DocumentId.HasValue => new TStarGiftAttributeIdPattern { DocumentId = a.DocumentId.Value },
        "backdrop" when a.BackdropId.HasValue => new TStarGiftAttributeIdBackdrop { BackdropId = a.BackdropId.Value },
        _ => null
    };

    private static IStarGiftAttributeId? AttributeId(IStarGiftAttribute a) => a switch
    {
        TStarGiftAttributeModel { Document: TDocument d } => new TStarGiftAttributeIdModel { DocumentId = d.Id },
        TStarGiftAttributePattern { Document: TDocument d } => new TStarGiftAttributeIdPattern { DocumentId = d.Id },
        TStarGiftAttributeBackdrop b => new TStarGiftAttributeIdBackdrop { BackdropId = b.BackdropId },
        _ => null
    };

    private static (int Kind, long Id) Key(IStarGiftAttributeId? id) => id switch
    {
        TStarGiftAttributeIdModel m => (1, m.DocumentId),
        TStarGiftAttributeIdPattern p => (2, p.DocumentId),
        TStarGiftAttributeIdBackdrop b => (3, b.BackdropId),
        _ => default
    };
}
