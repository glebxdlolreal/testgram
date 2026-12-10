using MyTelegram.Schema;

namespace MyTelegram.Messenger.Services.StarGifts;

/// <summary>
/// Per-caller and catalogue-wide values that are not stored on the gift type itself.
/// </summary>
/// <param name="PerUserRemains">How many more gifts of this type the caller may still buy.</param>
/// <param name="ResaleCount">Collectibles of this type currently listed for resale.</param>
/// <param name="ResellMinStars">Cheapest Stars resale listing of this type.</param>
/// <param name="UpgradeVariants">Number of collectible variants for this gift type.</param>
public sealed record StarGiftTlExtras(
    int? PerUserRemains = null,
    long? ResaleCount = null,
    long? ResellMinStars = null,
    int? UpgradeVariants = null);

/// <summary>
/// Builds the <c>starGift</c> TL object for a non-upgraded gift from its stored metadata.
/// </summary>
/// <remarks>
/// <para>
/// <c>starGift#313a9547</c> reuses single flag bits for several fields:
/// bit 0 marks <c>limited</c> <em>and</em> guards <c>availability_remains</c> /
/// <c>availability_total</c>; bit 1 marks <c>sold_out</c> <em>and</em> guards
/// <c>first_sale_date</c> / <c>last_sale_date</c>; bit 4 guards both <c>availability_resale</c> and
/// <c>resell_min_stars</c>; bit 8 marks <c>limited_per_user</c> and guards <c>per_user_total</c> /
/// <c>per_user_remains</c>; bit 11 marks <c>auction</c> and guards <c>auction_slug</c> /
/// <c>gifts_per_round</c> / <c>auction_start_date</c>. The generated serializer sets the bit from
/// any one member but only writes the members that have values, while the deserializer reads all of
/// them whenever the bit is set. An incomplete group therefore makes the client read every later
/// field at the wrong offset.
/// </para>
/// <para>
/// Rather than patch the auto-generated schema, this normalizes each group before serialization:
/// a flag is only claimed when every field it guards is present.
/// </para>
/// </remarks>
public static class StarGiftTlBuilder
{
    /// <summary>
    /// Maps stored gift metadata onto a wire-safe <see cref="TStarGift"/>.
    /// </summary>
    public static TStarGift Build(
        long giftId,
        long stars,
        long convertStars,
        long? upgradeStars,
        IDocument sticker,
        StarGiftDocument? meta,
        StarGiftTlExtras? extras = null)
    {
        extras ??= new StarGiftTlExtras();

        var hasAvailability = meta?.AvailabilityRemains is not null && meta.AvailabilityTotal is not null;
        var isLimited = (meta?.Limited ?? false) && hasAvailability;
        var hasSaleDates = meta?.FirstSaleDate is not null && meta.LastSaleDate is not null;
        var isSoldOut = (meta?.SoldOut ?? false) && hasSaleDates;
        var hasResale = extras.ResaleCount is > 0 && extras.ResellMinStars is > 0;
        var perUserRemains = extras.PerUserRemains ?? meta?.PerUserRemains;
        var hasPerUser = (meta?.LimitedPerUser ?? false) && meta!.PerUserTotal is not null && perUserRemains is not null;
        var isAuction = (meta?.IsAuction ?? false) && !string.IsNullOrEmpty(meta!.AuctionSlug) &&
                        meta.GiftsPerRound is > 0 && meta.AuctionStartDate is > 0;

        return new TStarGift
        {
            Id = giftId,
            Stars = stars,
            ConvertStars = convertStars,
            UpgradeStars = upgradeStars is > 0 ? upgradeStars : null,
            Title = meta?.Title,
            Birthday = meta?.Birthday ?? false,
            RequirePremium = meta?.RequirePremium ?? false,
            PeerColorAvailable = meta?.PeerColorAvailable ?? false,
            Limited = isLimited,
            SoldOut = isSoldOut,
            AvailabilityRemains = isLimited ? meta!.AvailabilityRemains : null,
            AvailabilityTotal = isLimited ? meta!.AvailabilityTotal : null,
            FirstSaleDate = isSoldOut ? meta!.FirstSaleDate : null,
            LastSaleDate = isSoldOut ? meta!.LastSaleDate : null,
            AvailabilityResale = hasResale ? extras.ResaleCount : null,
            ResellMinStars = hasResale ? extras.ResellMinStars : null,
            LimitedPerUser = hasPerUser,
            PerUserTotal = hasPerUser ? meta!.PerUserTotal : null,
            PerUserRemains = hasPerUser ? Math.Max(0, perUserRemains!.Value) : null,
            LockedUntilDate = meta?.LockedUntilDate is > 0 ? meta.LockedUntilDate : null,
            ReleasedBy = ReleasedBy(meta),
            Auction = isAuction,
            AuctionSlug = isAuction ? meta!.AuctionSlug : null,
            GiftsPerRound = isAuction ? meta!.GiftsPerRound : null,
            AuctionStartDate = isAuction ? meta!.AuctionStartDate : null,
            UpgradeVariants = extras.UpgradeVariants is > 0 ? extras.UpgradeVariants : null,
            Background = meta?.BackgroundCenterColor is { } center && meta.BackgroundEdgeColor is { } edge &&
                         meta.BackgroundTextColor is { } text
                ? new TStarGiftBackground { CenterColor = center, EdgeColor = edge, TextColor = text }
                : null,
            Sticker = sticker,
        };
    }

    /// <summary>
    /// Builds the catalogue entry of a gift type, as returned by <c>payments.getStarGifts</c> and
    /// embedded in new gift messages.
    /// </summary>
    public static TStarGift FromGift(StarGiftDocument gift, StarGiftTlExtras? extras = null) =>
        Build(gift.GiftId, gift.Stars, gift.ConvertStars, gift.UpgradeStars, Sticker(gift), gift, extras);

    /// <summary>
    /// The sticker document of a gift type.
    /// </summary>
    public static TDocument Sticker(StarGiftDocument gift) => StickerDocument(
        gift.DocumentId, gift.DocumentAccessHash, gift.FileReference, gift.DocumentDate, gift.MimeType,
        gift.DocumentSize, gift.DcId, gift.StickerAlt);

    /// <summary>
    /// The sticker document stored on a received gift (a snapshot of the type's sticker).
    /// </summary>
    public static TDocument Sticker(SavedStarGiftDocument gift, StarGiftDocument? meta) => meta != null
        ? Sticker(meta)
        : StickerDocument(gift.DocumentId, gift.DocumentAccessHash, gift.FileReference, gift.DocumentDate,
            gift.MimeType, gift.DocumentSize, gift.DcId, null);

    public static TDocument StickerDocument(long id, long accessHash, byte[]? fileReference, int date,
        string? mimeType, long size, int dcId, string? alt) => new()
    {
        Id = id,
        AccessHash = accessHash,
        FileReference = fileReference ?? [],
        Date = date,
        MimeType = string.IsNullOrEmpty(mimeType) ? "application/x-tgsticker" : mimeType,
        Size = size,
        DcId = dcId > 0 ? dcId : 2,
        Thumbs = null,
        VideoThumbs = null,
        Attributes =
        [
            new TDocumentAttributeImageSize { W = 512, H = 512 },
            new TDocumentAttributeSticker { Alt = string.IsNullOrEmpty(alt) ? "🎁" : alt, Stickerset = new TInputStickerSetEmpty() },
        ],
    };

    private static IPeer? ReleasedBy(StarGiftDocument? meta) => meta?.ReleasedByPeerId is not { } id || id == 0
        ? null
        : meta.ReleasedByPeerType switch
        {
            0 => new TPeerUser { UserId = id },
            1 => new TPeerChannel { ChannelId = id },
            _ => null
        };
}
