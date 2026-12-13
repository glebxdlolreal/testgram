using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.StarGifts;

public static class UpgradeAttributeHelper
{
    public static async Task<TVector<IStarGiftAttribute>> GetAllAsync(IMongoDatabase db, StarGiftDocument gift) =>
        Build(gift, await LoadAsync(db, [gift.GiftId]));

    internal static async Task<List<UpgradeConfigEntry>> LoadAsync(IMongoDatabase db, long[] ids, bool includeCraft = true)
    {
        var f = Builders<UpgradeConfigEntry>.Filter;
        var all = await db.GetCollection<UpgradeConfigEntry>("star-gift-upgrade-config")
            .Find(f.In(e => e.GiftId, ids.Append(0L)) | f.Exists(e => e.GiftId, false)).ToListAsync();
        if (!includeCraft) return all;

        var c = Builders<CraftAttributeConfigEntry>.Filter;
        var extra = await db.GetCollection<CraftAttributeConfigEntry>("star-gift-craft-config")
            .Find(c.Eq(e => e.Type, "model") & (c.In(e => e.GiftId, ids.Append(0L)) | c.Exists(e => e.GiftId, false)))
            .ToListAsync();
        all.AddRange(extra.Select(UniqueStarGiftHelper.ToUpgradeConfigEntry));
        // The legacy global craft seed can contain placeholder ids without registered documents.
        var global = all.Where(e => e.Crafted && e.GiftId == 0).Select(e => e.DocumentId ?? 0).ToArray();
        if (global.Length > 0)
        {
            var documents = await db.GetCollection<BsonDocument>("eventflow-documentreadmodel")
                .Find(Builders<BsonDocument>.Filter.In("DocumentId", global))
                .Project(Builders<BsonDocument>.Projection.Include("DocumentId")).ToListAsync();
            var registered = documents.Select(d => d["DocumentId"].ToInt64()).ToHashSet();
            all.RemoveAll(e => e.Crafted && e.GiftId == 0 && !registered.Contains(e.DocumentId ?? 0));
        }
        return all;
    }

    // Apply only to the detached read result. A later import can enable crafting for existing NFTs.
    internal static async Task ApplyCraftAvailabilityAsync(IMongoDatabase db, IEnumerable<UniqueStarGiftDocument> gifts,
        List<UpgradeConfigEntry>? entries = null)
    {
        var groups = gifts.Where(g => UniqueStarGiftHelper.CanCraftAt(g).HasValue).GroupBy(g => g.GiftId).ToArray();
        if (groups.Length == 0) return;
        entries ??= await LoadAsync(db, groups.Select(g => g.Key).ToArray());
        foreach (var group in groups)
        {
            if (Pool(entries, "model", group.Key, true).Count > 0) continue;
            foreach (var gift in group) gift.CraftChancePermille = 0;
        }
    }

    internal static List<UpgradeConfigEntry> Pool(List<UpgradeConfigEntry> entries, string type, long giftId, bool crafted = false)
    {
        var candidates = entries.Where(e => e.Type == type && e.Crafted == crafted &&
            (type == "backdrop" ? e.BackdropId.HasValue : e.DocumentId is not null and not 0));
        var scope = candidates.Any(e => e.GiftId == giftId) ? giftId : 0;
        return candidates.Where(e => e.GiftId == scope).DistinctBy(e => e.DocumentId ?? e.BackdropId)
            .OrderBy(e => e.DocumentId ?? e.BackdropId).ToList();
    }

    internal static TVector<IStarGiftAttribute> Build(StarGiftDocument gift, List<UpgradeConfigEntry> all)
    {
        var models = Pool(all, "model", gift.GiftId);
        var patterns = Pool(all, "pattern", gift.GiftId);
        var backdrops = Pool(all, "backdrop", gift.GiftId);
        var attrs = new TVector<IStarGiftAttribute>();

        foreach (var e in models)
            attrs.Add(new TStarGiftAttributeModel { Name = e.Name, Document = MakeDoc(e), RarityPermille = e.RarityPermille, Rarity = UniqueStarGiftHelper.Rarity(e.RarityTier, e.RarityPermille) });

        var craftModels = Pool(all, "model", gift.GiftId, true);
        foreach (var e in craftModels)
            attrs.Add(new TStarGiftAttributeModel { Crafted = true, Name = e.Name, Document = MakeDoc(e), RarityPermille = e.RarityPermille, Rarity = UniqueStarGiftHelper.Rarity(e.RarityTier, e.RarityPermille) });

        if (models.Count == 0)
            attrs.Add(new TStarGiftAttributeModel { Name = gift.Title ?? "Gift", Document = MakeGiftDoc(gift), RarityPermille = 1000, Rarity = new TStarGiftAttributeRarity { Permille = 1000 } });

        foreach (var e in patterns)
            attrs.Add(new TStarGiftAttributePattern { Name = e.Name, Document = MakeDoc(e), RarityPermille = e.RarityPermille, Rarity = UniqueStarGiftHelper.Rarity(e.RarityTier, e.RarityPermille) });
        if (patterns.Count == 0)
            attrs.Add(new TStarGiftAttributePattern { Name = gift.Title ?? "Gift", Document = MakeGiftDoc(gift), RarityPermille = 1000, Rarity = new TStarGiftAttributeRarity { Permille = 1000 } });

        foreach (var e in backdrops)
            attrs.Add(new TStarGiftAttributeBackdrop
            {
                Name = e.Name, BackdropId = e.BackdropId ?? 0,
                CenterColor = e.CenterColor ?? 0, EdgeColor = e.EdgeColor ?? 0,
                PatternColor = e.PatternColor ?? 0, TextColor = e.TextColor ?? 0,
                RarityPermille = e.RarityPermille,
                Rarity = UniqueStarGiftHelper.Rarity(e.RarityTier, e.RarityPermille),
            });
        if (backdrops.Count == 0)
            attrs.Add(new TStarGiftAttributeBackdrop
            {
                Name = "Default", BackdropId = 1,
                CenterColor = 0x2980B9, EdgeColor = 0x1A5276,
                PatternColor = 0x3498DB, TextColor = 0xFFFFFF,
                RarityPermille = 1000,
                Rarity = new TStarGiftAttributeRarity { Permille = 1000 },
            });

        return attrs;
    }

    internal static async Task<Dictionary<long, int>> VariantCountsAsync(IMongoDatabase mongoDatabase, IEnumerable<StarGiftDocument> gifts)
    {
        var upgradeIds = gifts.Where(g => g.UpgradeStars is > 0).Select(g => g.GiftId).Distinct().ToArray();
        var entries = upgradeIds.Length == 0 ? [] : await LoadAsync(mongoDatabase, upgradeIds, includeCraft: false);
        return upgradeIds.ToDictionary(id => id, id =>
        {
            // A regular upgrade picks each attribute independently, with one fallback per empty pool.
            var models = Math.Max(1, Pool(entries, "model", id).Count);
            var patterns = Math.Max(1, Pool(entries, "pattern", id).Count);
            var backdrops = Math.Max(1, Pool(entries, "backdrop", id).Count);
            return (int)Math.Min(int.MaxValue, (long)models * patterns * backdrops);
        });
    }

    /// <summary>
    /// Sample attributes for <c>payments.getStarGiftUpgradePreview</c>: a handful of models, patterns
    /// and backdrops (craft-only models excluded), which clients cycle through in the preview.
    /// </summary>
    public static async Task<TVector<IStarGiftAttribute>> GetSampleAsync(IMongoDatabase db, StarGiftDocument gift, int perKind = 8)
    {
        var attrs = await GetAllAsync(db, gift);
        var result = new TVector<IStarGiftAttribute>();
        foreach (var a in attrs.OfType<TStarGiftAttributeModel>().Where(a => !a.Crafted).Take(perKind)) result.Add(a);
        foreach (var a in attrs.OfType<TStarGiftAttributePattern>().Take(perKind)) result.Add(a);
        foreach (var a in attrs.OfType<TStarGiftAttributeBackdrop>().Take(perKind)) result.Add(a);
        return result;
    }

    private static IDocument MakeDoc(UpgradeConfigEntry e) => StarGiftTlBuilder.StickerDocument(
        e.DocumentId ?? 0, e.DocumentAccessHash ?? 0, e.FileReference, e.DocumentDate ?? 0, e.MimeType,
        e.DocumentSize ?? 0, e.DcId ?? 2, e.StickerAlt);

    private static IDocument MakeGiftDoc(StarGiftDocument gift) => StarGiftTlBuilder.Sticker(gift);
}
