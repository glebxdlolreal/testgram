using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace MyTelegram.Messenger.Services.StarGifts;

/// <summary>
/// Tracks an approved (or rejected) suggested post through its escrow lifecycle:
/// <list type="bullet">
///   <item><c>claiming</c> — atomic reservation during <c>messages.toggleSuggestedPostApproval</c></item>
///   <item><c>scheduled</c> — paid post queued in broadcast channel's <c>scheduled_messages</c>; hold clock has not started</item>
///   <item><c>published</c> — live on the broadcast channel; funds stay in escrow until <see cref="SettleAt"/></item>
///   <item><c>settling</c> — claimed by settlement worker to credit channel revenue</item>
///   <item><c>success</c> — channel credited with net proceeds after commission; <c>messageActionSuggestedPostSuccess</c> emitted</item>
///   <item><c>refunded</c> — deleted before <see cref="SettleAt"/> (or while scheduled); full gross refunded to payer</item>
///   <item><c>free_approved</c> / <c>rejected</c> — terminal idempotency guard for non-paid/rejected suggestions</item>
/// </list>
/// See https://corefork.telegram.org/api/suggested-posts
/// </summary>
[BsonIgnoreExtraElements]
public class SuggestedPostSettlementDocument
{
    public const string StatusClaiming = "claiming";
    public const string StatusScheduled = "scheduled";
    public const string StatusPublished = "published";
    public const string StatusSettling = "settling";
    public const string StatusSuccess = "success";
    public const string StatusRefunded = "refunded";
    public const string StatusFreeApproved = "free_approved";
    public const string StatusRejected = "rejected";
    /// <summary>Legacy status written before the escrow state machine existed.</summary>
    public const string StatusLegacyPending = "pending";

    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public string Id { get; set; } = string.Empty;

    /// <summary>The monoforum (direct-messages) channel where the original suggestion lives.</summary>
    public long MonoforumChannelId { get; set; }
    /// <summary>The broadcast channel (public channel &amp; revenue receiver).</summary>
    public long BroadcastChannelId { get; set; }
    /// <summary>The original suggested-post message id inside the monoforum.</summary>
    public int OriginalMsgId { get; set; }
    /// <summary>The scheduled message id inside the broadcast channel's schedule queue (when scheduled).</summary>
    public int? ScheduledChannelMsgId { get; set; }
    /// <summary>The published message id inside the broadcast channel (once live).</summary>
    public int? PublishedChannelMsgId { get; set; }

    /// <summary>Topic owner (the user who pays for paid suggested posts).</summary>
    public long AuthorUserId { get; set; }
    /// <summary>User who called <c>messages.toggleSuggestedPostApproval</c>.</summary>
    public long ApproverUserId { get; set; }
    /// <summary>Channel admin/creator user id used to post into the broadcast channel.</summary>
    public long PublisherUserId { get; set; }

    /// <summary>"stars", "ton", or "free".</summary>
    public string Currency { get; set; } = "stars";
    /// <summary>Legacy alias of <see cref="GrossAmount"/> kept for backwards compatibility with pre-escrow documents.</summary>
    public long Amount { get; set; }
    /// <summary>Full price debited from the payer (in whole stars or nanotons).</summary>
    public long GrossAmount { get; set; }
    /// <summary>Net whole-unit payout to the channel after commission (whole stars or nanotons).</summary>
    public long NetAmount { get; set; }
    /// <summary>Net fractional nanostars (0..999_999_999) for <c>stars</c> currency.</summary>
    public int NetNanos { get; set; }
    /// <summary>Commission permille applied at approval time (e.g. 850 = 85% to channel).</summary>
    public int CommissionPermille { get; set; } = 850;
    /// <summary>Shared ledger transaction id across payer debit, refund and channel credit rows.</summary>
    public string? TransactionId { get; set; }

    public int ApprovedAt { get; set; }
    /// <summary>Target Unix timestamp when the post is scheduled to publish.</summary>
    public int? ScheduledFor { get; set; }
    /// <summary>Actual Unix timestamp when the post became live on the broadcast channel.</summary>
    public int? PublishedAt { get; set; }
    /// <summary>Hold duration in seconds (<c>stars_suggested_post_age_min</c>).</summary>
    public int AgeMinSeconds { get; set; } = 86400;
    /// <summary>Unix timestamp after which the channel receives funds and <c>messageActionSuggestedPostSuccess</c> is emitted.</summary>
    public int? SettleAt { get; set; }

    /// <summary>Lifecycle status (see <c>Status*</c> constants).</summary>
    public string Status { get; set; } = StatusClaiming;

    /// <summary>Effective gross amount, falling back to legacy <see cref="Amount"/>.</summary>
    public long EffectiveGrossAmount => GrossAmount > 0 ? GrossAmount : Amount;

    /// <summary>Effective broadcast channel post id, falling back to legacy <see cref="OriginalMsgId"/>.</summary>
    public int EffectivePublishedChannelMsgId => PublishedChannelMsgId ?? OriginalMsgId;

    public static string BuildId(long monoforumChannelId, int originalMsgId) => $"sps-{monoforumChannelId}-{originalMsgId}";
}
