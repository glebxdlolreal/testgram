using MongoDB.Driver;
using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Collectibles of one gift type currently listed for resale, with the attribute catalogue and the
/// per-attribute counters the marketplace filters are built from.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getResaleStarGifts"/> </c></para>
/// </summary>
internal sealed class GetResaleStarGiftsHandler(
    IMongoDatabase mongoDatabase,
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService)
    : RpcResultObjectHandler<RequestGetResaleStarGifts, IResaleStarGifts>
{
    protected override async Task<IResaleStarGifts> HandleCoreAsync(IRequestInput input, RequestGetResaleStarGifts obj)
    {
        var type = await mongoDatabase.GetCollection<StarGiftDocument>("star-gifts").Find(d => d.GiftId == obj.GiftId).FirstOrDefaultAsync();
        if (type == null)
        {
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
        }

        var f = Builders<UniqueStarGiftDocument>.Filter;
        var filter = f.Eq(d => d.GiftId, obj.GiftId) & f.Ne(d => d.Burned, true) &
                     f.Or(f.Gt(d => d.ResellStars, 0L), f.Gt(d => d.ResellTon, 0L));
        if (obj.StarsOnly)
        {
            filter &= f.Gt(d => d.ResellStars, 0L) & f.Ne(d => d.ResaleTonOnly, true);
        }

        if (obj.ForCraft)
        {
            filter &= f.Ne(d => d.Crafted, true);
        }

        var listed = await mongoDatabase.GetCollection<UniqueStarGiftDocument>("unique-star-gifts").Find(filter).ToListAsync();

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
            var models = obj.Attributes.OfType<TStarGiftAttributeIdModel>().Select(a => a.DocumentId).ToHashSet();
            var patterns = obj.Attributes.OfType<TStarGiftAttributeIdPattern>().Select(a => a.DocumentId).ToHashSet();
            var backdrops = obj.Attributes.OfType<TStarGiftAttributeIdBackdrop>().Select(a => a.BackdropId).ToHashSet();
            matching = listed.Where(d =>
                (models.Count == 0 || d.Attributes.Any(a => a.Type == "model" && a.DocumentId is { } id && models.Contains(id))) &&
                (patterns.Count == 0 || d.Attributes.Any(a => a.Type == "pattern" && a.DocumentId is { } id && patterns.Contains(id))) &&
                (backdrops.Count == 0 || d.Attributes.Any(a => a.Type == "backdrop" && a.BackdropId is { } id && backdrops.Contains(id))))
                .ToList();
        }

        // Default order: most recently (re)priced first.
        IEnumerable<UniqueStarGiftDocument> ordered = obj.SortByPrice
            ? matching.OrderBy(d => d.ResellStars > 0 ? d.ResellStars : long.MaxValue).ThenBy(d => d.ResellTon).ThenBy(d => d.Num)
            : obj.SortByNum
                ? matching.OrderBy(d => d.Num)
                : matching.OrderByDescending(d => d.ResaleListedAt).ThenByDescending(d => d.Date);

        var skip = int.TryParse(obj.Offset, out var parsed) && parsed > 0 ? parsed : 0;
        var limit = obj.Limit is > 0 and <= 100 ? obj.Limit : 30;
        var page = ordered.Skip(skip).Take(limit).ToList();

        // The attribute catalogue is returned only when asked for (attributes_hash set) and changed.
        TVector<IStarGiftAttribute>? attributes = null;
        long? attributesHash = null;
        if (obj.AttributesHash.HasValue && string.IsNullOrEmpty(obj.Offset))
        {
            var all = await UpgradeAttributeHelper.GetAllAsync(mongoDatabase, type!);
            var hash = VectorHashHelper.ComputeHash(all.Select(a => AttributeId(a) is { } id ? Key(id) : 0L));
            if (hash == 0) hash = 1;
            if (obj.AttributesHash.Value != hash)
            {
                attributes = all;
                attributesHash = hash;
            }
        }

        var userIds = page.Where(d => d.OwnerUserId > 0).Select(d => d.OwnerUserId).Distinct().ToList();
        var channelIds = page.Where(d => d.OwnerChannelId > 0).Select(d => d.OwnerChannelId).Distinct().ToList();
        var users = userIds.Count > 0 ? await userConverterService.GetUserListAsync(input, userIds, layer: input.Layer) : [];
        var chats = channelIds.Count > 0 ? await chatConverterService.GetChannelListAsync(input, channelIds, layer: input.Layer) : [];

        return new TResaleStarGifts
        {
            Count = matching.Count,
            Gifts = new TVector<IStarGift>(page.Select(d => (IStarGift)UniqueStarGiftHelper.ToTl(d))),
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

    private static long Key(IStarGiftAttributeId? id) => id switch
    {
        TStarGiftAttributeIdModel m => m.DocumentId * 4 + 1,
        TStarGiftAttributeIdPattern p => p.DocumentId * 4 + 2,
        TStarGiftAttributeIdBackdrop b => (long)b.BackdropId * 4 + 3,
        _ => 0
    };
}
