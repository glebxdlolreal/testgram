using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace MyTelegram.Messenger.Services.StarGifts;

/// <summary>
/// Per-user TON balance, stored in nanotons (1 TON = 1_000_000_000 nanotons).
/// </summary>
[BsonIgnoreExtraElements]
public class TonBalanceDocument
{
    [BsonId]
    public ObjectId Id { get; set; }
    public long UserId { get; set; }
    /// <summary>Balance in nanotons.</summary>
    public long Balance { get; set; }
}

/// <summary>
/// TON transaction history (parallel to <see cref="StarsTransactionDocument"/>).
/// Amount is stored in nanotons: positive = incoming, negative = outgoing.
/// </summary>
[BsonIgnoreExtraElements]
public class TonTransactionDocument
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public string Id { get; set; } = string.Empty;
    public string TransactionId { get; set; } = string.Empty;
    public long UserId { get; set; }
    /// <summary>Amount in nanotons. Positive = incoming, negative = outgoing.</summary>
    public long Amount { get; set; }
    public int Date { get; set; }
    public bool Gift { get; set; }
    public bool Refund { get; set; }
    public bool Pending { get; set; }
    public bool Failed { get; set; }
    public bool StargiftResale { get; set; }
    public bool Offer { get; set; }
    public string? StargiftSlug { get; set; }
    public long? PeerUserId { get; set; }
    public long? PeerChannelId { get; set; }
    /// <summary>
    /// Non-peer counterparty (<see cref="StarsTransactionPeerKind"/>), e.g. <c>Ads</c> for bot ad
    /// revenue proceeds or <c>Fragment</c> for deposits/withdrawals.
    /// </summary>
    public string? PeerKind { get; set; }
    public string? Title { get; set; }
    public string? Description { get; set; }
    public int? TransactionDate { get; set; }
    public string? TransactionUrl { get; set; }
    public int? AdsProceedsFromDate { get; set; }
    public int? AdsProceedsToDate { get; set; }
    public int? StarrefCommissionPermille { get; set; }
    public long? StarrefPeerUserId { get; set; }
    public long? StarrefPeerChannelId { get; set; }
    public long? StarrefAmount { get; set; }
    /// <summary><c>starsTransaction.paid_messages</c>: set to 1 for suggested-post TON payments so TDLib classifies them properly.</summary>
    public int? PaidMessages { get; set; }
}
