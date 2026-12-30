using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.StarGifts;

public static class UniqueStarGiftHelper
{
    internal static double StarsPerNanoton(IAppConfigHelper? appConfigHelper)
    {
        var starsRate = appConfigHelper?.GetInt64Value("stars_usd_sell_rate_x1000", UniqueStarGiftHelper.StarsUsdSellRateX1000) ?? 0;
        var tonRate = appConfigHelper?.GetDoubleValue("ton_usd_rate", StarGiftOfferService.TonUsdRate) ?? 0;
        if (starsRate <= 0) starsRate = UniqueStarGiftHelper.StarsUsdSellRateX1000;
        if (tonRate <= 0) tonRate = StarGiftOfferService.TonUsdRate;
        return tonRate * 100_000 / starsRate / 1_000_000_000;
    }

    public static TStarGiftUnique ToTl(
        UniqueStarGiftDocument doc,
        Func<long, bool>? documentExists = null,
        bool? themeAvailableOverride = null,
        IAppConfigHelper? appConfigHelper = null)
    {
        var attrs = new TVector<IStarGiftAttribute>();
        var sourceAttributes = EnsureRenderableAttributeSet(doc.Attributes);
        foreach (var a in sourceAttributes)
        {
            // Do not drop model/pattern just because the document read model is
            // missing: clients need the complete collectible attribute tuple
            // (model + pattern + backdrop).  Some seeded/test gifts have valid
            // document ids that are not present in eventflow-documentreadmodel;
            // filtering them made NFTs render as background-only.
            IStarGiftAttribute attr = a.Type switch
            {
                "backdrop" => new TStarGiftAttributeBackdrop
                {
                    Name = a.Name,
                    BackdropId = a.BackdropId ?? 0,
                    CenterColor = a.CenterColor ?? 0,
                    EdgeColor = a.EdgeColor ?? 0,
                    PatternColor = a.PatternColor ?? 0,
                    TextColor = a.TextColor ?? 0,
                    RarityPermille = a.RarityPermille,
                    Rarity = Rarity(a.RarityTier, a.RarityPermille),
                },
                "pattern" => new TStarGiftAttributePattern
                {
                    Name = a.Name,
                    Document = MakeDoc(a),
                    RarityPermille = a.RarityPermille,
                    Rarity = Rarity(a.RarityTier, a.RarityPermille),
                },
                _ => new TStarGiftAttributeModel
                {
                    Crafted = a.Crafted,
                    Name = a.Name,
                    Document = MakeDoc(a),
                    RarityPermille = a.RarityPermille,
                    Rarity = Rarity(a.RarityTier, a.RarityPermille),
                },
            };
            attrs.Add(attr);
        }

        // Add original details attribute only while the collectible still keeps
        // the original provenance. After drop-original-details the client must
        // not receive either the sender or the original recipient row.
        if (!doc.OriginalDetailsDropped)
        {
            var originalRecipientId = doc.OriginalRecipientUserId > 0 ? doc.OriginalRecipientUserId : doc.OwnerUserId;
            attrs.Add(new TStarGiftAttributeOriginalDetails
            {
                RecipientId = originalRecipientId > 0
                    ? (IPeer)new TPeerUser { UserId = originalRecipientId }
                    : new TPeerChannel { ChannelId = doc.OwnerChannelId },
                SenderId = doc.NameHidden || doc.FromUserId == 0 ? null : new TPeerUser { UserId = doc.FromUserId },
                Date = doc.Date,
                Message = doc.MessageText != null ? new TTextWithEntities { Text = doc.MessageText, Entities = doc.MessageEntities ?? [] } : null,
            });
        }

        // TDLib expects Stars first and nanotons second, including on TON-only sales.
        var tonOnly = doc.ResellTon > 0 && (doc.ResaleTonOnly || doc.ResellStars <= 0);
        TVector<IStarsAmount>? resellAmount = null;
        if (!doc.Burned && (tonOnly || doc.ResellStars > 0 && !doc.ResaleTonOnly))
        {
            var rate = StarsPerNanoton(appConfigHelper);
            resellAmount = [
                new TStarsAmount { Amount = tonOnly ? (long)Math.Ceiling(doc.ResellTon * rate) : doc.ResellStars, Nanos = 0 },
                new TStarsTonAmount { Amount = doc.ResellTon > 0 ? doc.ResellTon : (long)Math.Ceiling(doc.ResellStars / rate) }
            ];
        }

        var valueStars = doc.LastResaleStars is > 0 ? doc.LastResaleStars.Value : doc.InitialSaleStars;
        var themeAvailable = themeAvailableOverride ?? doc.ThemeAvailable;
        IPeer? themePeer = null;
        if (!doc.Burned && doc.ThemePeerId is > 0)
        {
            themePeer = doc.ThemePeerType == (int)PeerType.Channel
                ? new TPeerChannel { ChannelId = doc.ThemePeerId.Value }
                : new TPeerUser { UserId = doc.ThemePeerId.Value };
        }

        return new TStarGiftUnique
        {
            ThemeAvailable = themeAvailable,
            ThemePeer = themePeer,
            Id = doc.UniqueId,
            GiftId = doc.GiftId,
            Title = doc.Title,
            Slug = doc.Slug,
            Num = doc.Num,
            GiftAddress = doc.NftAddress,
            OwnerAddress = doc.NftOwnerAddress,
            OwnerId = doc.Burned
                ? null
                : doc.OwnerChannelId > 0
                    ? new TPeerChannel { ChannelId = doc.OwnerChannelId }
                    : doc.OwnerUserId > 0 ? new TPeerUser { UserId = doc.OwnerUserId } : null,
            Attributes = attrs,
            AvailabilityIssued = doc.AvailabilityIssued,
            AvailabilityTotal = doc.AvailabilityTotal,
            ResellAmount = resellAmount,
            ResaleTonOnly = tonOnly && resellAmount != null,
            // value_* is a fiat estimate: the last price paid, converted with stars_usd_sell_rate_x1000.
            ValueAmount = valueStars > 0 ? StarsToUsdCents(valueStars) : null,
            ValueCurrency = valueStars > 0 ? "USD" : null,
            ValueUsdAmount = valueStars > 0 ? StarsToUsdCents(valueStars) : null,
            OfferMinStars = doc.OfferMinStars > 0 && !doc.Burned && (doc.OwnerUserId > 0 || doc.OwnerChannelId > 0) ? doc.OfferMinStars : null,
            Burned = doc.Burned,
            Crafted = doc.Crafted,
            CraftChancePermille = doc.Burned || doc.Crafted || CraftChance(doc) is <= 0 or > 1000 ? null : CraftChance(doc),
        };
    }


    /// <summary><c>stars_usd_sell_rate_x1000</c>: USD cents per 1000 Stars.</summary>
    public const long StarsUsdSellRateX1000 = 1410;

    public static long StarsToUsdCents(long stars) => stars * StarsUsdSellRateX1000 / 1000;

    /// <summary>Per-gift contribution to the success rate of a craft, in permille.</summary>
    public const int DefaultCraftChancePermille = 250;

    public static int CraftChance(UniqueStarGiftDocument doc) =>
        doc.CraftChancePermille ?? DefaultCraftChancePermille;

    // Zero means unavailable to Android and TDLib. A past timestamp enables immediate crafting.
    public static int? CanCraftAt(UniqueStarGiftDocument doc) =>
        !doc.Burned && !doc.Crafted && doc.NftJob == null && doc.NftOwnerAddress == null &&
        doc.OwnerUserId > 0 && doc.OwnerChannelId == 0 &&
        CraftChance(doc) is > 0 and <= 1000 ? Math.Max(1, doc.Date) : null;

    public static IStarGiftAttributeRarity Rarity(string? tier, int permille) => tier?.ToLowerInvariant() switch
    {
        "uncommon" => new TStarGiftAttributeRarityUncommon(),
        "rare" => new TStarGiftAttributeRarityRare(),
        "epic" => new TStarGiftAttributeRarityEpic(),
        "legendary" => new TStarGiftAttributeRarityLegendary(),
        _ => new TStarGiftAttributeRarity { Permille = permille },
    };

    private static UniqueGiftAttribute[] EnsureRenderableAttributeSet(UniqueGiftAttribute[] attributes)
    {
        var result = attributes.ToList();

        var hasModel = result.Any(a => a.Type == "model");
        var hasPattern = result.Any(a => a.Type == "pattern");
        var hasBackdrop = result.Any(a => a.Type == "backdrop");
        var docSource = result.FirstOrDefault(a =>
            (a.Type == "model" || a.Type == "pattern") && a.DocumentId.HasValue);

        if (!hasModel && docSource != null)
            result.Insert(0, CopyDocumentAttribute(docSource, "model", docSource.Name));

        if (!hasPattern && docSource != null)
            result.Add(CopyDocumentAttribute(docSource, "pattern", docSource.Name));

        if (!hasBackdrop)
        {
            result.Add(new UniqueGiftAttribute
            {
                Type = "backdrop",
                Name = "Default",
                RarityPermille = 100,
                BackdropId = 1,
                CenterColor = 0x2980B9,
                EdgeColor = 0x1A5276,
                PatternColor = 0x3498DB,
                TextColor = 0xFFFFFF,
            });
        }

        return result.ToArray();
    }

    private static UniqueGiftAttribute CopyDocumentAttribute(UniqueGiftAttribute source, string type, string name) => new()
    {
        Type = type,
        Name = name,
        RarityPermille = source.RarityPermille > 0 ? source.RarityPermille : 100,
        Crafted = source.Crafted,
        RarityTier = source.RarityTier,
        DocumentId = source.DocumentId,
        DocumentAccessHash = source.DocumentAccessHash,
        FileReference = source.FileReference,
        DocumentDate = source.DocumentDate,
        MimeType = source.MimeType,
        DocumentSize = source.DocumentSize,
        DcId = source.DcId,
    };

    private static IDocument MakeDoc(UniqueGiftAttribute a) => StarGiftTlBuilder.StickerDocument(
        a.DocumentId ?? 0, a.DocumentAccessHash ?? 0, a.FileReference, a.DocumentDate ?? 0, a.MimeType,
        a.DocumentSize ?? 0, a.DcId ?? 2, a.StickerAlt);

    public static async Task<long> NextUniqueIdAsync(IMongoDatabase db)
    {
        var counter = await db.GetCollection<MongoDB.Bson.BsonDocument>("counters")
            .FindOneAndUpdateAsync(
                MongoDB.Driver.Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("_id", "unique-star-gift"),
                MongoDB.Driver.Builders<MongoDB.Bson.BsonDocument>.Update.Inc("seq", 1L),
                new FindOneAndUpdateOptions<MongoDB.Bson.BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After }
            );
        return counter["seq"].AsInt64;
    }

    public static async Task<int> NextNumForGiftAsync(IMongoDatabase db, long giftId)
    {
        var counter = await db.GetCollection<MongoDB.Bson.BsonDocument>("counters")
            .FindOneAndUpdateAsync(
                MongoDB.Driver.Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("_id", $"unique-gift-num-{giftId}"),
                MongoDB.Driver.Builders<MongoDB.Bson.BsonDocument>.Update.Inc("seq", 1),
                new FindOneAndUpdateOptions<MongoDB.Bson.BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After }
            );
        return counter["seq"].AsInt32;
    }

    // Generate random attributes from DB config, fallback to gift sticker if no config
    public static async Task<UniqueGiftAttribute[]> GenerateAttributesAsync(IMongoDatabase db, StarGiftDocument gift, bool crafted = false,
        IReadOnlyList<UniqueStarGiftDocument>? sources = null, IAppConfigHelper? config = null)
    {
        var all = await UpgradeAttributeHelper.LoadAsync(db, [gift.GiftId], crafted);
        var models = UpgradeAttributeHelper.Pool(all, "model", gift.GiftId, crafted);
        var patterns = UpgradeAttributeHelper.Pool(all, "pattern", gift.GiftId);
        var backdrops = UpgradeAttributeHelper.Pool(all, "backdrop", gift.GiftId);
        if (crafted && models.Count == 0) StarGiftErrors.Throw("STARGIFT_CRAFT_UNAVAILABLE");

        // Fallback: use gift sticker as model/pattern if no config
        UniqueGiftAttribute Pick(List<UpgradeConfigEntry> list, string type)
        {
            if (list.Count == 0)
                return new UniqueGiftAttribute
                {
                    Type = type, Name = gift.Title ?? "Gift",
                    RarityPermille = 100,
                    Crafted = crafted && type == "model",
                    DocumentId = gift.DocumentId, DocumentAccessHash = gift.DocumentAccessHash,
                    FileReference = gift.FileReference, DocumentDate = gift.DocumentDate,
                    MimeType = gift.MimeType, DocumentSize = gift.DocumentSize, DcId = gift.DcId,
                };
            var e = WeightedRandom(list);
            return new UniqueGiftAttribute
            {
                Type = type, Name = e.Name, RarityPermille = e.RarityPermille,
                RarityTier = e.RarityTier, StickerAlt = e.StickerAlt,
                Crafted = crafted && type == "model",
                DocumentId = e.DocumentId, DocumentAccessHash = e.DocumentAccessHash,
                FileReference = e.FileReference, DocumentDate = e.DocumentDate,
                MimeType = e.MimeType, DocumentSize = e.DocumentSize, DcId = e.DcId,
            };
        }

        UniqueGiftAttribute PickBackdrop()
        {
            if (backdrops.Count == 0)
                return new UniqueGiftAttribute { Type = "backdrop", Name = "Default", RarityPermille = 100, BackdropId = 1, CenterColor = 0x2980B9, EdgeColor = 0x1A5276, PatternColor = 0x3498DB, TextColor = 0xFFFFFF };
            var e = WeightedRandom(backdrops);
            return new UniqueGiftAttribute
            {
                Type = "backdrop", Name = e.Name, RarityPermille = e.RarityPermille,
                RarityTier = e.RarityTier,
                BackdropId = e.BackdropId, CenterColor = e.CenterColor,
                EdgeColor = e.EdgeColor, PatternColor = e.PatternColor, TextColor = e.TextColor,
            };
        }

        if (!crafted || sources == null) return [Pick(models, "model"), Pick(patterns, "pattern"), PickBackdrop()];

        var odds = InheritanceOdds(sources.Count, config);
        var pattern = Inherit("pattern", patterns, Random.Shared.Next(1000));
        var backdrop = Inherit("backdrop", backdrops, Random.Shared.Next(1000));
        return [Pick(models, "model"), pattern ?? Pick(patterns, "pattern"), backdrop ?? PickBackdrop()];

        UniqueGiftAttribute? Inherit(string type, List<UpgradeConfigEntry> pool, int roll)
        {
            var groups = sources.Select(g => g.Attributes.FirstOrDefault(a => a.Type == type))
                .OfType<UniqueGiftAttribute>().GroupBy(a => type == "pattern" ? a.DocumentId : a.BackdropId)
                .Where(g => g.Key.HasValue).ToArray();
            foreach (var group in groups)
            {
                roll -= odds[group.Count() - 1];
                if (roll < 0) return group.First();
            }
            // A fresh draw excludes the source values whenever a different variant exists.
            var alternatives = pool.Where(e => groups.All(g => g.Key != (type == "pattern" ? e.DocumentId : e.BackdropId))).ToList();
            if (alternatives.Count > 0)
            {
                pool.Clear();
                pool.AddRange(alternatives);
            }
            return pool.Count == 0 ? groups.FirstOrDefault()?.First() : null;
        }
    }

    private static int[] InheritanceOdds(int count, IAppConfigHelper? config)
    {
        if (config?.GetAppConfig() is TJsonObject obj &&
            obj.Value.OfType<TJsonObjectValue>().FirstOrDefault(v => v.Key == "stargifts_craft_attribute_permilles")?.Value is TJsonArray rows &&
            rows.Value.ElementAtOrDefault(count - 1) is TJsonArray row && row.Value.Count == count &&
            row.Value.All(v => v is TJsonNumber { Value: >= 0 and <= 1000 }))
            return row.Value.OfType<TJsonNumber>().Select(n => (int)n.Value).ToArray();
        return count switch
        {
            1 => [100], 2 => [80, 400], 3 => [70, 350, 700], _ => [60, 300, 600, 1000]
        };
    }


    internal static UpgradeConfigEntry ToUpgradeConfigEntry(CraftAttributeConfigEntry e) => new()
    {
        Crafted = true,
        Type = e.Type,
        GiftId = e.GiftId,
        Name = e.Name,
        RarityPermille = e.RarityPermille,
        RarityTier = e.RarityTier,
        DocumentId = e.DocumentId,
        DocumentAccessHash = e.DocumentAccessHash,
        FileReference = e.FileReference,
        DocumentDate = e.DocumentDate,
        MimeType = e.MimeType,
        DocumentSize = e.DocumentSize,
        DcId = e.DcId,
        BackdropId = e.BackdropId,
        CenterColor = e.CenterColor,
        EdgeColor = e.EdgeColor,
        PatternColor = e.PatternColor,
        TextColor = e.TextColor,
    };

    private static T WeightedRandom<T>(List<T> items) where T : UpgradeConfigEntry
    {
        var total = items.Sum(e => e.RarityPermille);
        var r = Random.Shared.Next(total);
        var acc = 0;
        foreach (var e in items) { acc += e.RarityPermille; if (r < acc) return e; }
        return items[^1];
    }

    // Sync fallback (used by preview when no DB available)
    public static UniqueGiftAttribute[] GenerateAttributes(StarGiftDocument gift)
    {
        var rng = Random.Shared;
        var backdrops = new[]
        {
            new { Name = "Crimson", BackdropId = 1, Center = 0xC0392B, Edge = 0x922B21, Pattern = 0xE74C3C, Text = 0xFFFFFF },
            new { Name = "Azure",   BackdropId = 2, Center = 0x2980B9, Edge = 0x1A5276, Pattern = 0x3498DB, Text = 0xFFFFFF },
            new { Name = "Emerald", BackdropId = 3, Center = 0x27AE60, Edge = 0x1E8449, Pattern = 0x2ECC71, Text = 0xFFFFFF },
            new { Name = "Gold",    BackdropId = 4, Center = 0xF39C12, Edge = 0xB7770D, Pattern = 0xF1C40F, Text = 0x000000 },
            new { Name = "Violet",  BackdropId = 5, Center = 0x8E44AD, Edge = 0x6C3483, Pattern = 0x9B59B6, Text = 0xFFFFFF },
        };
        var bd = backdrops[rng.Next(backdrops.Length)];

        return
        [
            new UniqueGiftAttribute
            {
                Type = "model",
                Name = gift.Title ?? "Gift",
                RarityPermille = rng.Next(10, 500),
                DocumentId = gift.DocumentId,
                DocumentAccessHash = gift.DocumentAccessHash,
                FileReference = gift.FileReference,
                DocumentDate = gift.DocumentDate,
                MimeType = gift.MimeType,
                DocumentSize = gift.DocumentSize,
                DcId = gift.DcId,
            },
            new UniqueGiftAttribute
            {
                Type = "pattern",
                Name = gift.Title ?? "Gift",
                RarityPermille = rng.Next(10, 300),
                DocumentId = gift.DocumentId,
                DocumentAccessHash = gift.DocumentAccessHash,
                FileReference = gift.FileReference,
                DocumentDate = gift.DocumentDate,
                MimeType = gift.MimeType,
                DocumentSize = gift.DocumentSize,
                DcId = gift.DcId,
            },
            new UniqueGiftAttribute
            {
                Type = "backdrop",
                Name = bd.Name,
                RarityPermille = rng.Next(10, 300),
                BackdropId = bd.BackdropId,
                CenterColor = bd.Center,
                EdgeColor = bd.Edge,
                PatternColor = bd.Pattern,
                TextColor = bd.Text,
            },
        ];
    }
}
