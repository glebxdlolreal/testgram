using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.StarGifts;

public static class UpgradeAttributeHelper
{
    public static async Task<TVector<IStarGiftAttribute>> GetAllAsync(IMongoDatabase db, StarGiftDocument gift)
    {
        var col = db.GetCollection<UpgradeConfigEntry>("star-gift-upgrade-config");
        // Pull both the gift-specific pool (GiftId == this gift) and the
        // global default pool (GiftId absent or 0). The "GiftId missing"
        // branch is needed because the original seed for the global pattern /
        // backdrop / model variants didn't write the field at all.
        var filter = Builders<UpgradeConfigEntry>.Filter.Or(
            Builders<UpgradeConfigEntry>.Filter.Eq(e => e.GiftId, gift.GiftId),
            Builders<UpgradeConfigEntry>.Filter.Eq(e => e.GiftId, 0L),
            Builders<UpgradeConfigEntry>.Filter.Exists("GiftId", false));
        var all = await col.Find(filter).ToListAsync();

        var models = ScopedRegularAttributes(all, "model", gift.GiftId);
        var patterns = ScopedRegularAttributes(all, "pattern", gift.GiftId);
        var backdrops = ScopedRegularAttributes(all, "backdrop", gift.GiftId);

        var attrs = new TVector<IStarGiftAttribute>();

        foreach (var e in models.Where(e => !e.Crafted))
            attrs.Add(new TStarGiftAttributeModel { Name = e.Name, Document = MakeDoc(e), RarityPermille = e.RarityPermille, Rarity = UniqueStarGiftHelper.Rarity(e.RarityTier, e.RarityPermille) });

        // Craft-only models are returned with the crafted flag so clients can filter them out of the
        // upgrade preview and show only them in the crafting UI. Only models scoped to this gift type.
        foreach (var e in models.Where(e => e.Crafted))
            attrs.Add(new TStarGiftAttributeModel { Crafted = true, Name = e.Name, Document = MakeDoc(e), RarityPermille = e.RarityPermille, Rarity = UniqueStarGiftHelper.Rarity(e.RarityTier, e.RarityPermille) });
        var craftModels = await LoadGiftSpecificCraftModelsAsync(db, gift.GiftId);
        foreach (var e in craftModels)
            attrs.Add(new TStarGiftAttributeModel { Crafted = true, Name = e.Name, Document = MakeDoc(e), RarityPermille = e.RarityPermille, Rarity = UniqueStarGiftHelper.Rarity(e.RarityTier, e.RarityPermille) });

        if (models.Count == 0 && craftModels.Count == 0)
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

    /// <summary>Number of regular (non-craft) collectible variants of a gift type: <c>starGift.upgrade_variants</c>.</summary>
    public static async Task<int> CountVariantsAsync(IMongoDatabase db, StarGiftDocument gift)
    {
        var attrs = await GetAllAsync(db, gift);
        return attrs.OfType<TStarGiftAttributeModel>().Count(a => !a.Crafted);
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

    private static T WeightedRandom<T>(List<T> items) where T : class
    {
        var total = items.Sum(GetRarityPermille);
        if (total <= 0) return items[^1];
        var r = Random.Shared.Next(total);
        var acc = 0;
        foreach (var e in items) { acc += GetRarityPermille(e); if (r < acc) return e; }
        return items[^1];
    }

    private static int GetRarityPermille(object item) => item switch
    {
        UpgradeConfigEntry e => e.RarityPermille,
        CraftAttributeConfigEntry e => e.RarityPermille,
        TStarGiftAttributeModel e => e.RarityPermille,
        TStarGiftAttributePattern e => e.RarityPermille,
        TStarGiftAttributeBackdrop e => e.RarityPermille,
        _ => 1
    };

    private static List<UpgradeConfigEntry> ScopedRegularAttributes(List<UpgradeConfigEntry> all, string type, long giftId)
    {
        var specific = all.Where(e => e.Type == type && e.GiftId == giftId).ToList();
        return specific.Count > 0
            ? specific
            : all.Where(e => e.Type == type && e.GiftId == 0).ToList();
    }

    private static async Task<List<CraftAttributeConfigEntry>> LoadGiftSpecificCraftModelsAsync(IMongoDatabase db, long giftId)
    {
        var col = db.GetCollection<CraftAttributeConfigEntry>("star-gift-craft-config");
        var filter = Builders<CraftAttributeConfigEntry>.Filter.And(
            Builders<CraftAttributeConfigEntry>.Filter.Eq(e => e.Type, "model"),
            Builders<CraftAttributeConfigEntry>.Filter.Eq(e => e.GiftId, giftId));
        return await col.Find(filter).ToListAsync();
    }

    private static IDocument MakeDoc(UpgradeConfigEntry e) => StarGiftTlBuilder.StickerDocument(
        e.DocumentId ?? 0, e.DocumentAccessHash ?? 0, e.FileReference, e.DocumentDate ?? 0, e.MimeType,
        e.DocumentSize ?? 0, e.DcId ?? 2, e.StickerAlt);

    private static IDocument MakeDoc(CraftAttributeConfigEntry e) => new TDocument
    {
        Id = e.DocumentId ?? 0, AccessHash = e.DocumentAccessHash ?? 0,
        FileReference = e.FileReference ?? [], Date = e.DocumentDate ?? 0,
        MimeType = e.MimeType ?? "application/x-tgsticker",
        Size = e.DocumentSize ?? 0, DcId = e.DcId ?? 2,
        Attributes = [new TDocumentAttributeSticker { Alt = "🎁", Stickerset = new TInputStickerSetEmpty() }],
    };

    private static IDocument MakeGiftDoc(StarGiftDocument gift) => StarGiftTlBuilder.Sticker(gift);
}
