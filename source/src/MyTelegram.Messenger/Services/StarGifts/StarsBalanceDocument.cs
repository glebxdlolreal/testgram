using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace MyTelegram.Messenger.Services.StarGifts;

[BsonIgnoreExtraElements]
public class StarsBalanceDocument
{
    [BsonId]
    public ObjectId Id { get; set; }
    public long UserId { get; set; }
    public long Balance { get; set; }
    public int Nanos { get; set; }
}

[BsonIgnoreExtraElements]
public class StarsTransactionDocument
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public string Id { get; set; } = string.Empty;
    public string TransactionId { get; set; } = string.Empty;
    public long UserId { get; set; }
    public long Amount { get; set; }   // positive = incoming, negative = outgoing
    public int Nanos { get; set; }
    public long? GrossStars { get; set; }
    public int Date { get; set; }
    public bool Gift { get; set; }

    /// <summary>This row *is* a refund, as opposed to having *been* refunded.</summary>
    public bool Refund { get; set; }

    /// <summary>
    /// When this charge was refunded, so payments.refundStarsCharge can answer
    /// CHARGE_ALREADY_REFUNDED instead of paying the same charge back twice.
    /// </summary>
    public int? RefundedAt { get; set; }
    // peer info
    public long? PeerUserId { get; set; }
    public long? PeerChannelId { get; set; }
    public string? Title { get; set; }
    public string? Description { get; set; }
    public bool StargiftUpgrade { get; set; }
    public bool StargiftAuctionBid { get; set; }
    public bool Offer { get; set; }
    public string? StargiftSlug { get; set; }
    public int? PremiumGiftMonths { get; set; }
    // affiliate info
    public int? StarrefCommissionPermille { get; set; }
    public long? StarrefPeerUserId { get; set; }
    public long? StarrefPeerChannelId { get; set; }
    public long? StarrefAmount { get; set; }
    // layer-223 starsTransaction flags that were previously not persisted
    public bool Pending { get; set; }
    public bool Failed { get; set; }
    public bool Reaction { get; set; }
    public bool BusinessTransfer { get; set; }
    public bool StargiftResale { get; set; }
    public bool PostsSearch { get; set; }
    public bool StargiftPrepaidUpgrade { get; set; }
    public bool StargiftDropOriginalDetails { get; set; }
    public bool PhonegroupMessage { get; set; }
    public int? PaidMessages { get; set; }

    /// <summary><c>starsTransaction.floodskip_number</c>: the paid broadcast messages this row bills.</summary>
    public int? FloodskipNumber { get; set; }
    public int? MsgId { get; set; }
    /// <summary><c>starsTransaction.giveaway_post_id</c>: launch message id for incoming Star giveaway prizes.</summary>
    public int? GiveawayPostId { get; set; }
    public int? TransactionDate { get; set; }
    public string? TransactionUrl { get; set; }
    public int? AdsProceedsFromDate { get; set; }
    public int? AdsProceedsToDate { get; set; }
    public List<byte[]>? ExtendedMedia { get; set; }

    /// <summary>
    /// Non-peer counterparty (<see cref="StarsTransactionPeerKind"/>) for rows without
    /// <see cref="PeerUserId"/>/<see cref="PeerChannelId"/>, e.g. a top-up through the premium bot.
    /// </summary>
    public string? PeerKind { get; set; }

    /// <summary>Subscription this charge belongs to, for <c>payments.getStarsTransactions</c>' <c>subscription_id</c>.</summary>
    public string? SubscriptionId { get; set; }
    public int? SubscriptionPeriod { get; set; }

    /// <summary><c>starsTransaction.bot_payload</c>: only on the bot's own row.</summary>
    public byte[]? BotPayload { get; set; }

    /// <summary>Serialized <c>WebDocument</c> shown as <c>starsTransaction.photo</c>.</summary>
    public byte[]? Photo { get; set; }
}

/// <summary>Counterparties of a Stars transaction that are not a user or channel.</summary>
public static class StarsTransactionPeerKind
{
    public const string AppStore = "AppStore";
    public const string PlayMarket = "PlayMarket";
    public const string PremiumBot = "PremiumBot";
    public const string Fragment = "Fragment";
    public const string Ads = "Ads";
    public const string Api = "API";
}
