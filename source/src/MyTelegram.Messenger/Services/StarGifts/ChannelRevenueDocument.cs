using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace MyTelegram.Messenger.Services.StarGifts;

/// <summary>
/// Per-channel/bot revenue balance, separated by currency (stars or ton/nanotons).
/// CurrentBalance is the amount currently available, OverallRevenue is the sum of all credits ever
/// (never decreases — used by payments.starsRevenueStats overall_revenue).
/// </summary>
[BsonIgnoreExtraElements]
public class ChannelRevenueDocument
{
    [BsonId]
    public ObjectId Id { get; set; }
    /// <summary>Channel id (positive) or bot user id, owner of the balance.</summary>
    public long PeerId { get; set; }
    /// <summary>"stars" or "ton".</summary>
    public string Currency { get; set; } = "stars";
    /// <summary>Current available balance (in stars or nanotons).</summary>
    public long CurrentBalance { get; set; }
    /// <summary>Fractional nanostars (0..999_999_999) for <c>stars</c> currency.</summary>
    public int CurrentBalanceNanos { get; set; }
    /// <summary>Total revenue ever received (never decreases by withdrawal).</summary>
    public long OverallRevenue { get; set; }
    /// <summary>Fractional nanostars (0..999_999_999) for <c>stars</c> currency overall revenue.</summary>
    public int OverallRevenueNanos { get; set; }
}

[BsonIgnoreExtraElements]
public class ChannelRevenueTransactionDocument
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public string Id { get; set; } = string.Empty;
    public string TransactionId { get; set; } = string.Empty;
    public long PeerId { get; set; }
    public string Currency { get; set; } = "stars";
    /// <summary>Positive = incoming, negative = outgoing (withdrawal/refund).</summary>
    public long Amount { get; set; }
    /// <summary>Fractional nanostars for <c>stars</c> currency (same sign as <see cref="Amount"/> or positive when whole is 0).</summary>
    public int Nanos { get; set; }
    public int Date { get; set; }
    public bool Refund { get; set; }
    public bool Pending { get; set; }
    public bool Failed { get; set; }
    /// <summary><c>starsTransaction.reaction</c>: proceeds of a paid reaction.</summary>
    public bool Reaction { get; set; }
    public bool StargiftResale { get; set; }
    public bool Offer { get; set; }
    public string? StargiftSlug { get; set; }
    /// <summary><c>starsTransaction.paid_messages</c>: paid messages / suggested-post proceeds count.</summary>
    public int? PaidMessages { get; set; }
    public long? SourceUserId { get; set; }
    public long? SourceChannelId { get; set; }
    /// <summary>
    /// Non-peer counterparty (<see cref="StarsTransactionPeerKind"/>), e.g. <c>Ads</c> for ad revenue
    /// proceeds or <c>Fragment</c> for withdrawals/refunds.
    /// </summary>
    public string? PeerKind { get; set; }
    public string? Title { get; set; }
    public string? Description { get; set; }
    public int? MsgId { get; set; }
    public List<byte[]>? ExtendedMedia { get; set; }
    public int? TransactionDate { get; set; }
    public string? TransactionUrl { get; set; }
    public int? AdsProceedsFromDate { get; set; }
    public int? AdsProceedsToDate { get; set; }
    public int? StarrefCommissionPermille { get; set; }
    public long? StarrefPeerUserId { get; set; }
    public long? StarrefPeerChannelId { get; set; }
    public long? StarrefAmount { get; set; }

    /// <summary>
    /// Star subscription this sale belongs to, for <c>payments.getStarsTransactions</c>' <c>subscription_id</c>.
    /// See https://corefork.telegram.org/api/subscriptions
    /// </summary>
    public string? SubscriptionId { get; set; }

    /// <summary><c>starsTransaction.subscription_period</c>: marks the row as a subscription sale.</summary>
    public int? SubscriptionPeriod { get; set; }
}
