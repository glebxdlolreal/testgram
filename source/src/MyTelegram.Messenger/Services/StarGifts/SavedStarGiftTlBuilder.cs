using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.StarGifts;

/// <summary>
/// Builds <c>savedStarGift</c> objects for a page of stored gifts with batched lookups (gift types,
/// collectibles, collections), and collects the peers the page references.
/// See https://corefork.telegram.org/constructor/savedStarGift
/// </summary>
public sealed class SavedStarGiftTlBuilder
{
    private readonly IMongoDatabase _db;
    private readonly Dictionary<long, StarGiftDocument> _types;
    private readonly Dictionary<string, UniqueStarGiftDocument> _uniques;
    private readonly List<StarGiftCollectionDocument> _collections;

    public HashSet<long> UserIds { get; } = [];
    public HashSet<long> ChannelIds { get; } = [];

    private SavedStarGiftTlBuilder(IMongoDatabase db, Dictionary<long, StarGiftDocument> types,
        Dictionary<string, UniqueStarGiftDocument> uniques, List<StarGiftCollectionDocument> collections)
    {
        _db = db;
        _types = types;
        _uniques = uniques;
        _collections = collections;
    }

    public static async Task<SavedStarGiftTlBuilder> CreateAsync(IMongoDatabase db, IReadOnlyCollection<SavedStarGiftDocument> docs)
    {
        var giftIds = docs.Select(d => d.GiftId).Distinct().ToList();
        var types = giftIds.Count == 0
            ? new Dictionary<long, StarGiftDocument>()
            : (await db.GetCollection<StarGiftDocument>("star-gifts")
                .Find(Builders<StarGiftDocument>.Filter.In(d => d.GiftId, giftIds)).ToListAsync())
            .GroupBy(d => d.GiftId).ToDictionary(g => g.Key, g => g.First());

        var slugs = docs.Where(d => d.IsUnique && d.UniqueSlug != null).Select(d => d.UniqueSlug!).Distinct().ToList();
        var uniques = slugs.Count == 0
            ? new Dictionary<string, UniqueStarGiftDocument>()
            : (await db.GetCollection<UniqueStarGiftDocument>("unique-star-gifts")
                .Find(Builders<UniqueStarGiftDocument>.Filter.In(d => d.Slug, slugs)).ToListAsync())
            .GroupBy(d => d.Slug).ToDictionary(g => g.Key, g => g.First());

        var userOwners = docs.Where(d => d.OwnerChannelId == 0).Select(d => d.OwnerUserId).Distinct().ToList();
        var channelOwners = docs.Where(d => d.OwnerChannelId > 0).Select(d => d.OwnerChannelId).Distinct().ToList();
        var f = Builders<StarGiftCollectionDocument>.Filter;
        var collectionFilter = f.Or(
            f.In(d => d.OwnerChannelId, channelOwners.DefaultIfEmpty(-1)),
            f.And(f.Eq(d => d.OwnerChannelId, 0L), f.In(d => d.OwnerUserId, userOwners.DefaultIfEmpty(-1))));
        var collections = docs.Count == 0
            ? []
            : await db.GetCollection<StarGiftCollectionDocument>("star-gift-collections").Find(collectionFilter).ToListAsync();

        return new SavedStarGiftTlBuilder(db, types, uniques, collections);
    }

    public StarGiftDocument? GetType(long giftId) => _types.GetValueOrDefault(giftId);

    public UniqueStarGiftDocument? GetUnique(SavedStarGiftDocument doc) =>
        doc.IsUnique && doc.UniqueSlug != null ? _uniques.GetValueOrDefault(doc.UniqueSlug) : null;

    /// <summary>Ids of the owner's collections that contain the gift.</summary>
    public List<int> CollectionIdsOf(SavedStarGiftDocument doc, int? msgId) => _collections
        .Where(c => c.OwnerChannelId == doc.OwnerChannelId && (doc.OwnerChannelId > 0 || c.OwnerUserId == doc.OwnerUserId))
        .Where(c => c.Items.Any(i => StarGiftCollectionHelper.Matches(i, doc, msgId)))
        .Select(c => c.CollectionId)
        .ToList();

    /// <summary>The <c>StarGift</c> carried by a stored gift: the collectible when upgraded.</summary>
    public IStarGift BuildGift(SavedStarGiftDocument doc)
    {
        var unique = GetUnique(doc);
        if (unique != null)
        {
            var metaType = GetType(doc.GiftId);
            return UniqueStarGiftHelper.ToTl(unique, themeAvailableOverride: unique.ThemeAvailable || (metaType?.ThemeAvailable ?? false));
        }

        var meta = GetType(doc.GiftId);
        return StarGiftTlBuilder.Build(doc.GiftId, doc.Stars, doc.ConvertStars,
            meta?.UpgradeStars ?? doc.UpgradeStars, StarGiftTlBuilder.Sticker(doc, meta), meta);
    }

    public async Task<TSavedStarGift> BuildAsync(SavedStarGiftDocument doc, bool viewerIsOwner, int now)
    {
        var isChannel = doc.OwnerChannelId > 0;
        int? msgId = isChannel ? null : await SavedStarGiftMsgIdHelper.ResolveAsync(_db, doc);
        var unique = GetUnique(doc);
        var meta = GetType(doc.GiftId);
        var isUnique = unique != null;

        // The recipient always sees who sent the gift; name_hidden only hides it from profile viewers.
        IPeer? fromId = null;
        if (viewerIsOwner || !doc.NameHidden)
        {
            if (doc.FromChannelId > 0)
            {
                fromId = new TPeerChannel { ChannelId = doc.FromChannelId };
                ChannelIds.Add(doc.FromChannelId);
            }
            else if (doc.FromUserId > 0 && !PeerKindHelper.IsSystemUserId(doc.FromUserId))
            {
                fromId = new TPeerUser { UserId = doc.FromUserId };
                UserIds.Add(doc.FromUserId);
            }
        }

        if (unique != null)
        {
            if (unique.OwnerUserId > 0) UserIds.Add(unique.OwnerUserId);
            if (unique.OwnerChannelId > 0) ChannelIds.Add(unique.OwnerChannelId);
            if (!unique.OriginalDetailsDropped)
            {
                if (unique.OriginalRecipientUserId > 0) UserIds.Add(unique.OriginalRecipientUserId);
                if (unique.FromUserId > 0 && !unique.NameHidden) UserIds.Add(unique.FromUserId);
            }
            if (!unique.Burned && unique.ThemePeerId is > 0)
            {
                if (unique.ThemePeerType == (int)PeerType.Channel)
                    ChannelIds.Add(unique.ThemePeerId.Value);
                else
                    UserIds.Add(unique.ThemePeerId.Value);
            }
        }

        ITextWithEntities? message = !string.IsNullOrEmpty(doc.MessageText) && (viewerIsOwner || !doc.NameHidden)
            ? new TTextWithEntities { Text = doc.MessageText, Entities = doc.MessageEntities ?? new TVector<IMessageEntity>() }
            : null;

        int? Active(int? at) => at.HasValue && at.Value > now ? at : null;
        var cooldown = Latest(doc.CanTransferAt, unique?.TransferLockedUntil);
        var upgradable = !isUnique && (meta?.UpgradeStars ?? doc.UpgradeStars) is > 0;
        var collectionIds = viewerIsOwner ? CollectionIdsOf(doc, msgId) : [];

        return new TSavedStarGift
        {
            Gift = BuildGift(doc),
            FromId = fromId,
            Date = doc.Date,
            Message = message,
            MsgId = msgId,
            SavedId = isChannel ? doc.RandomId : null,
            NameHidden = doc.NameHidden,
            Unsaved = !doc.Saved,
            PinnedToTop = doc.PinnedToTop,
            CanUpgrade = upgradable,
            UpgradeSeparate = !isUnique && doc.UpgradeSeparate,
            // convert_stars is only offered for gifts that can still be turned into Stars.
            ConvertStars = !isUnique && !doc.IsAuction && !doc.Converted && doc.ConvertStars > 0 ? doc.ConvertStars : null,
            // Set only when the upgrade is already paid for (Android adds it to the gift value).
            UpgradeStars = !isUnique && doc.PrepaidUpgrade ? (doc.UpgradeStars ?? meta?.UpgradeStars) : null,
            PrepaidUpgradeHash = !isUnique && !doc.PrepaidUpgrade && upgradable ? doc.PrepaidUpgradeHash : null,
            // tdlib treats the presence of transfer_stars as "can be transferred"; 0 means free.
            TransferStars = isUnique && viewerIsOwner && !unique!.Burned ? 0 : null,
            CanTransferAt = isUnique ? Active(cooldown) : null,
            CanResellAt = isUnique ? Active(Latest(doc.CanResellAt, cooldown)) : null,
            CanCraftAt = isUnique && !unique!.Crafted ? Active(Latest(doc.CanCraftAt, cooldown)) : null,
            DropOriginalDetailsStars = isUnique && viewerIsOwner && !unique!.OriginalDetailsDropped
                ? meta?.DropOriginalDetailsStars ?? StarGiftLimits.DefaultDropOriginalDetailsStars
                : null,
            GiftNum = doc.GiftNum is > 0 ? doc.GiftNum : null,
            CollectionId = collectionIds.Count > 0 ? new TVector<int>(collectionIds) : null,
        };
    }

    public static int? Latest(params int?[] values)
    {
        int? result = null;
        foreach (var value in values)
        {
            if (value.HasValue && (!result.HasValue || value.Value > result.Value))
                result = value.Value;
        }

        return result;
    }
}
