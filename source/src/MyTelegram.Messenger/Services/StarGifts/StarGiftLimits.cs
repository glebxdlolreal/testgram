namespace MyTelegram.Messenger.Services.StarGifts;

/// <summary>
/// Server side limits of the gift surface. Each value mirrors the client configuration key the
/// clients read from <c>help.getAppConfig</c> (see <c>AppConfigHelper</c>), so what the UI offers and
/// what the server accepts never disagree.
/// See https://corefork.telegram.org/api/config
/// </summary>
public static class StarGiftLimits
{
    /// <summary><c>stargifts_message_length_max</c>.</summary>
    public const int MessageLengthMax = 128;

    /// <summary><c>stargifts_convert_period_max</c>, seconds.</summary>
    public const int ConvertPeriodMax = 604800;

    /// <summary><c>stargifts_pinned_to_top_limit</c>.</summary>
    public const int PinnedToTopLimit = 6;

    /// <summary><c>stargifts_collections_limit</c>.</summary>
    public const int CollectionsLimit = 10;

    /// <summary><c>stargifts_collection_gifts_limit</c>.</summary>
    public const int CollectionGiftsLimit = 500;

    /// <summary><c>stars_stargift_resale_amount_min</c> / <c>_max</c>.</summary>
    public const long ResaleStarsMin = 125;
    public const long ResaleStarsMax = 100000;

    /// <summary><c>stars_stargift_resale_commission_permille</c>: the seller keeps this share.</summary>
    public const int ResaleStarsCommissionPermille = 800;

    /// <summary><c>ton_stargift_resale_amount_min</c> / <c>_max</c>, nanotons.</summary>
    public const long ResaleTonMin = 1_000_000_000;
    public const long ResaleTonMax = 100_000_000_000_000;

    /// <summary><c>ton_stargift_resale_commission_permille</c>.</summary>
    public const int ResaleTonCommissionPermille = 900;

    /// <summary>Cooldown before a freshly upgraded/acquired collectible may be transferred or resold.</summary>
    public const int TransferCooldownSeconds = 21 * 24 * 60 * 60;

    /// <summary>Default price of <c>inputInvoiceStarGiftDropOriginalDetails</c> when the gift type sets none.</summary>
    public const long DefaultDropOriginalDetailsStars = 25;

    /// <summary>Offer durations accepted by <c>payments.sendStarGiftOffer</c>.</summary>
    public static readonly int[] OfferDurations = [21600, 43200, 86400, 129600, 172800, 259200];

    /// <summary>How long a <c>payments.getStarGiftAuctionState</c> call subscribes to auction updates.</summary>
    public const int AuctionSubscriptionSeconds = 60;

    /// <summary>Lifetime of a gift payment form.</summary>
    public const int PaymentFormTtlSeconds = 600;

    public static long SellerShare(long price, bool ton, IAppConfigHelper? appConfigHelper = null)
    {
        var permille = Math.Clamp(
            ton ? GetResaleTonCommissionPermille(appConfigHelper) : GetResaleStarsCommissionPermille(appConfigHelper),
            0, 1000);
        return price * permille / 1000;
    }

    public static bool IsBlocked(IAppConfigHelper? appConfigHelper) =>
        appConfigHelper?.GetBoolValue("stargifts_blocked", false) ?? false;

    public static bool IsResaleAllowed(bool ton, IAppConfigHelper? appConfigHelper)
    {
        if (appConfigHelper == null) return true;
        var mode = appConfigHelper.GetStringValue(ton ? "stargifts_ton_resale" : "stargifts_stars_resale", "default");
        return !string.Equals(mode, "hidden", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(mode, "disabled", StringComparison.OrdinalIgnoreCase);
    }

    public static int GetMessageLengthMax(IAppConfigHelper? appConfigHelper) =>
        appConfigHelper?.GetInt32Value("stargifts_message_length_max", MessageLengthMax) ?? MessageLengthMax;

    public static int GetConvertPeriodMax(IAppConfigHelper? appConfigHelper) =>
        appConfigHelper?.GetInt32Value("stargifts_convert_period_max", ConvertPeriodMax) ?? ConvertPeriodMax;

    public static int GetPinnedToTopLimit(IAppConfigHelper? appConfigHelper) =>
        appConfigHelper?.GetInt32Value("stargifts_pinned_to_top_limit", PinnedToTopLimit) ?? PinnedToTopLimit;

    public static int GetCollectionsLimit(IAppConfigHelper? appConfigHelper) =>
        appConfigHelper?.GetInt32Value("stargifts_collections_limit", CollectionsLimit) ?? CollectionsLimit;

    public static int GetCollectionGiftsLimit(IAppConfigHelper? appConfigHelper) =>
        appConfigHelper?.GetInt32Value("stargifts_collection_gifts_limit", CollectionGiftsLimit) ?? CollectionGiftsLimit;

    public static long GetResaleStarsMin(IAppConfigHelper? appConfigHelper) =>
        appConfigHelper?.GetInt64Value("stars_stargift_resale_amount_min", ResaleStarsMin) ?? ResaleStarsMin;

    public static long GetResaleStarsMax(IAppConfigHelper? appConfigHelper) =>
        appConfigHelper?.GetInt64Value("stars_stargift_resale_amount_max", ResaleStarsMax) ?? ResaleStarsMax;

    public static int GetResaleStarsCommissionPermille(IAppConfigHelper? appConfigHelper) =>
        appConfigHelper?.GetInt32Value("stars_stargift_resale_commission_permille", ResaleStarsCommissionPermille) ?? ResaleStarsCommissionPermille;

    public static long GetResaleTonMin(IAppConfigHelper? appConfigHelper) =>
        appConfigHelper?.GetInt64Value("ton_stargift_resale_amount_min", ResaleTonMin) ?? ResaleTonMin;

    public static long GetResaleTonMax(IAppConfigHelper? appConfigHelper) =>
        appConfigHelper?.GetInt64Value("ton_stargift_resale_amount_max", ResaleTonMax) ?? ResaleTonMax;

    public static int GetResaleTonCommissionPermille(IAppConfigHelper? appConfigHelper) =>
        appConfigHelper?.GetInt32Value("ton_stargift_resale_commission_permille", ResaleTonCommissionPermille) ?? ResaleTonCommissionPermille;
}

/// <summary>
/// Documented gift RPC errors that are not part of the generated <c>RpcErrors</c> table.
/// </summary>
public static class StarGiftErrors
{
    public static void Throw(string message, int code = 400) => throw new RpcException(new RpcError(code, message));

    public static void NotFound() => RpcErrors.RpcErrors400.StargiftNotFound.ThrowRpcError();
    public static void NotUnique() => Throw("STARGIFT_NOT_UNIQUE");
    public static void NotOwner() => Throw("STARGIFT_NOT_OWNER");
    public static void OwnerInvalid() => RpcErrors.RpcErrors400.StargiftOwnerInvalid.ThrowRpcError();
    public static void MessageIdInvalid() => RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
    public static void SavedIdEmpty() => RpcErrors.RpcErrors400.SavedIdEmpty.ThrowRpcError();
    public static void PeerInvalid() => RpcErrors.RpcErrors400.StargiftPeerInvalid.ThrowRpcError();
    public static void CollectionIdInvalid() => Throw("COLLECTION_ID_INVALID");
    public static void TooEarly(string kind, int seconds) => Throw($"STARGIFT_{kind}_TOO_EARLY_{Math.Max(1, seconds)}");
}
