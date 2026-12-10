using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Centralized validation, sanitization, commission math, and service-action builders for
/// <a href="https://corefork.telegram.org/api/suggested-posts">Telegram Suggested Posts</a>.
/// Constants mirror <see cref="MyTelegram.Messenger.Services.Impl.AppConfigHelper"/>.
/// </summary>
public static class SuggestedPostHelper
{
    public const int StarsAmountMin = 5;
    public const int StarsAmountMax = 100_000;
    public const int StarsCommissionPermille = 850;

    public const long TonAmountMin = 10_000_000L;
    public const long TonAmountMax = 10_000_000_000_000L;
    public const int TonCommissionPermille = 850;

    public const int FutureMinSeconds = 300;
    public const int FutureMaxSeconds = 2_678_400;
    public const int AgeMinSeconds = 86_400;

    /// <summary>TDLib rejects approving a suggested post whose schedule_date is more than 24h in the past.</summary>
    public const int MaxPastScheduleAgeSeconds = 86_400;

    /// <summary>Bot API / TDLib limit for <c>reject_comment</c>.</summary>
    public const int MaxRejectCommentLength = 128;

    /// <summary>
    /// Exact <c>starsTransaction.title</c> checked by TDLib <c>StarManager</c> to classify
    /// <c>starTransactionTypeSuggestedPostPaymentSend</c> and <c>tonTransactionTypeSuggestedPostPayment</c>.
    /// </summary>
    public const string TransactionTitle = "Suggested Post";

    public static int GetAgeMinSeconds(IAppConfigHelper? appConfigHelper = null) =>
        appConfigHelper?.GetInt32Value("stars_suggested_post_age_min", AgeMinSeconds) ?? AgeMinSeconds;

    /// <summary>
    /// Validates and sanitizes a client-supplied <see cref="ISuggestedPost"/> for sending or forwarding
    /// into a monoforum. Strips client-set <c>accepted</c>/<c>rejected</c> flags so callers cannot forge
    /// pre-approved suggestions.
    /// </summary>
    public static TSuggestedPost? ValidateAndSanitizeForSend(
        ISuggestedPost? suggestedPost,
        IChannelReadModel? targetChannel,
        IChannelReadModel? linkedBroadcastChannel,
        int? sendScheduleDate,
        int nowUnix,
        bool hasQuickReplyShortcut = false,
        IAppConfigHelper? appConfigHelper = null)
    {
        if (suggestedPost == null)
        {
            return null;
        }

        if (targetChannel is not { IsMonoforum: true })
        {
            RpcErrors.RpcErrors400.SuggestedPostPeerInvalid.ThrowRpcError();
        }

        if (linkedBroadcastChannel is not { Broadcast: true, BroadcastMessagesAllowed: true })
        {
            RpcErrors.RpcErrors400.SuggestedPostPeerInvalid.ThrowRpcError();
        }

        if (hasQuickReplyShortcut)
        {
            RpcErrors.RpcErrors400.SuggestedPostPeerInvalid.ThrowRpcError();
        }

        // TDLib MessagesManager.cpp: scheduled messages cannot carry suggested_post.
        if (sendScheduleDate.HasValue)
        {
            RpcErrors.RpcErrors400.ScheduleDateInvalid.ThrowRpcError();
        }

        var price = ValidatePriceOrThrow(suggestedPost.Price, appConfigHelper);
        var scheduleDate = suggestedPost.ScheduleDate;
        if (scheduleDate.HasValue)
        {
            ValidateScheduleDateRangeOrThrow(scheduleDate.Value, nowUnix, appConfigHelper);
        }

        return CreateSanitized(price, scheduleDate, accepted: false, rejected: false);
    }

    /// <summary>
    /// Validates and sanitizes a <see cref="ISuggestedPost"/> saved on a cloud draft.
    /// Drafts do not fail on slightly stale timestamps (matching TDLib <c>DraftMessage</c>), but still
    /// require a monoforum peer, valid price bounds, and non-forged acceptance flags.
    /// </summary>
    public static TSuggestedPost? ValidateAndSanitizeForDraft(
        ISuggestedPost? suggestedPost,
        bool isMonoforum,
        IAppConfigHelper? appConfigHelper = null)
    {
        if (suggestedPost == null)
        {
            return null;
        }

        if (!isMonoforum)
        {
            RpcErrors.RpcErrors400.SuggestedPostPeerInvalid.ThrowRpcError();
        }

        var price = ValidatePriceOrThrow(suggestedPost.Price, appConfigHelper);
        int? scheduleDate = suggestedPost.ScheduleDate is > 0 ? suggestedPost.ScheduleDate : null;
        if (suggestedPost.ScheduleDate is < 0)
        {
            RpcErrors.RpcErrors400.ScheduleDateInvalid.ThrowRpcError();
        }

        return CreateSanitized(price, scheduleDate, accepted: false, rejected: false);
    }

    /// <summary>
    /// Validates an explicit <c>schedule_date</c> (either when sending a suggested post or overriding the
    /// publish time in <c>messages.toggleSuggestedPostApproval</c>).
    /// </summary>
    public static void ValidateScheduleDateRangeOrThrow(
        int scheduleDate,
        int nowUnix,
        IAppConfigHelper? appConfigHelper = null)
    {
        var futureMin = appConfigHelper?.GetInt32Value("stars_suggested_post_future_min", FutureMinSeconds) ?? FutureMinSeconds;
        var futureMax = appConfigHelper?.GetInt32Value("stars_suggested_post_future_max", FutureMaxSeconds) ?? FutureMaxSeconds;

        if (scheduleDate < nowUnix + futureMin)
        {
            RpcErrors.RpcErrors400.ScheduleDateInvalid.ThrowRpcError();
        }

        if (scheduleDate > nowUnix + futureMax)
        {
            RpcErrors.RpcErrors400.ScheduleDateTooLate.ThrowRpcError();
        }
    }

    /// <summary>
    /// Refuses media types that cannot be published as a suggested post (polls, checklists, paid media,
    /// invoices, dice, live locations, games, self-destructing TTL media).
    /// </summary>
    public static void ValidateInputMediaOrThrow(IInputMedia? media)
    {
        switch (media)
        {
            case null:
                return;
            case TInputMediaPoll:
                RpcErrors.RpcErrors403.ChatSendPollForbidden.ThrowRpcError();
                break;
            case TInputMediaTodo:
            case TInputMediaPaidMedia:
            case TInputMediaInvoice:
            case TInputMediaDice:
            case TInputMediaGeoLive:
            case TInputMediaGame:
                RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();
                break;
            case TInputMediaUploadedPhoto { TtlSeconds: > 0 }:
            case TInputMediaPhoto { TtlSeconds: > 0 }:
            case TInputMediaPhotoExternal { TtlSeconds: > 0 }:
            case TInputMediaUploadedDocument { TtlSeconds: > 0 }:
            case TInputMediaDocument { TtlSeconds: > 0 }:
            case TInputMediaDocumentExternal { TtlSeconds: > 0 }:
                RpcErrors.RpcErrors400.TtlMediaInvalid.ThrowRpcError();
                break;
        }
    }

    /// <summary>
    /// Refuses forwarding unsupported message media as a suggested post.
    /// </summary>
    public static void ValidateMessageMediaOrThrow(IMessageMedia? media)
    {
        switch (media)
        {
            case null:
            case TMessageMediaEmpty:
                return;
            case TMessageMediaPoll:
                RpcErrors.RpcErrors403.ChatSendPollForbidden.ThrowRpcError();
                break;
            case TMessageMediaToDo:
            case TMessageMediaPaidMedia:
            case TMessageMediaInvoice:
            case TMessageMediaDice:
            case TMessageMediaGeoLive:
            case TMessageMediaGame:
                RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();
                break;
            case TMessageMediaPhoto { TtlSeconds: > 0 }:
            case TMessageMediaDocument { TtlSeconds: > 0 }:
                RpcErrors.RpcErrors400.TtlMediaInvalid.ThrowRpcError();
                break;
        }
    }

    public static IStarsAmount? ValidatePriceOrThrow(IStarsAmount? price, IAppConfigHelper? appConfigHelper = null)
    {
        if (price == null)
        {
            return null;
        }

        switch (price)
        {
            case TStarsAmount stars:
                var starsMin = appConfigHelper?.GetInt64Value("stars_suggested_post_amount_min", StarsAmountMin) ?? StarsAmountMin;
                var starsMax = appConfigHelper?.GetInt64Value("stars_suggested_post_amount_max", StarsAmountMax) ?? StarsAmountMax;
                if (stars.Nanos != 0 || stars.Amount < starsMin || stars.Amount > starsMax)
                {
                    RpcErrors.RpcErrors400.SuggestedPostAmountInvalid.ThrowRpcError();
                }

                return new TStarsAmount { Amount = stars.Amount, Nanos = 0 };

            case TStarsTonAmount ton:
                var tonMin = appConfigHelper?.GetInt64Value("ton_suggested_post_amount_min", TonAmountMin) ?? TonAmountMin;
                var tonMax = appConfigHelper?.GetInt64Value("ton_suggested_post_amount_max", TonAmountMax) ?? TonAmountMax;
                if (ton.Amount < tonMin || ton.Amount > tonMax)
                {
                    RpcErrors.RpcErrors400.SuggestedPostAmountInvalid.ThrowRpcError();
                }

                return new TStarsTonAmount { Amount = ton.Amount };

            default:
                RpcErrors.RpcErrors400.SuggestedPostAmountInvalid.ThrowRpcError();
                return null;
        }
    }

    public static TSuggestedPost CreateSanitized(
        IStarsAmount? price,
        int? scheduleDate,
        bool accepted,
        bool rejected)
    {
        var post = new TSuggestedPost
        {
            Accepted = accepted,
            Rejected = rejected,
            Price = price,
            ScheduleDate = scheduleDate
        };
        post.Flags = post.CalculateFlags();
        return post;
    }

    /// <summary>
    /// Computes the channel's net payout after Telegram's commission permille:
    /// <list type="bullet">
    ///   <item>Stars: <c>gross * 850 / 1000</c> split into whole stars and exact nanostars (e.g. 5 Stars -&gt; 4 Stars + 250_000_000 nanos).</item>
    ///   <item>TON: <c>grossNanotons * 850 / 1000</c> in nanotons (nanos = 0).</item>
    /// </list>
    /// </summary>
    public static (long NetWhole, int NetNanos, int CommissionPermille) CalculateNetProceeds(
        string currency,
        long grossAmount,
        IAppConfigHelper? appConfigHelper = null)
    {
        if (grossAmount <= 0)
        {
            return (0, 0, 0);
        }

        if (currency == ChannelRevenueHelper.TonCurrency)
        {
            var tonCommission = Math.Clamp(
                appConfigHelper?.GetInt32Value("ton_suggested_post_commission_permille", TonCommissionPermille) ?? TonCommissionPermille,
                0, 1000);
            var netNanotons = grossAmount * tonCommission / 1000L;
            return (netNanotons, 0, tonCommission);
        }

        // 1 Star = 1_000_000_000 nanostars, so 1 millistar = 1_000_000 nanostars.
        var starsCommission = Math.Clamp(
            appConfigHelper?.GetInt32Value("stars_suggested_post_commission_permille", StarsCommissionPermille) ?? StarsCommissionPermille,
            0, 1000);
        var totalMillistars = grossAmount * starsCommission;
        var netWhole = totalMillistars / 1000L;
        var netNanos = (int)((totalMillistars % 1000L) * 1_000_000L);
        return (netWhole, netNanos, starsCommission);
    }

    /// <summary>
    /// Builds <see cref="TMessageActionSuggestedPostApproval"/> with strictly spec-compliant flags:
    /// <list type="bullet">
    ///   <item><c>balance_too_low</c>: sets <c>BalanceTooLow = true</c> and <c>Price</c>; omits <c>ScheduleDate</c> and <c>RejectComment</c>.</item>
    ///   <item><c>rejected</c>: sets <c>Rejected = true</c> and optional <c>RejectComment</c>; omits <c>Price</c> and <c>ScheduleDate</c>.</item>
    ///   <item>approved: sets <c>Price</c> (if paid) and <c>ScheduleDate</c> (scheduled timestamp or actual immediate publish time).</item>
    /// </list>
    /// </summary>
    public static TMessageActionSuggestedPostApproval BuildApprovalAction(
        ISuggestedPost? suggestedPost,
        bool rejected,
        bool balanceTooLow,
        string? rejectComment,
        int? effectivePublishDate)
    {
        if (balanceTooLow)
        {
            return new TMessageActionSuggestedPostApproval
            {
                Rejected = false,
                BalanceTooLow = true,
                Price = (suggestedPost as TSuggestedPost)?.Price,
                ScheduleDate = null,
                RejectComment = null
            };
        }

        if (rejected)
        {
            return new TMessageActionSuggestedPostApproval
            {
                Rejected = true,
                BalanceTooLow = false,
                RejectComment = string.IsNullOrWhiteSpace(rejectComment) ? null : rejectComment.Trim(),
                ScheduleDate = null,
                Price = null
            };
        }

        return new TMessageActionSuggestedPostApproval
        {
            Rejected = false,
            BalanceTooLow = false,
            RejectComment = null,
            ScheduleDate = effectivePublishDate,
            Price = (suggestedPost as TSuggestedPost)?.Price
        };
    }

    public static bool IsSuggestionPending(ISuggestedPost? suggestedPost)
    {
        return suggestedPost is TSuggestedPost { Accepted: false, Rejected: false };
    }

    public static bool IsSuggestionFinalized(ISuggestedPost? suggestedPost)
    {
        return suggestedPost is TSuggestedPost { Accepted: true } or TSuggestedPost { Rejected: true };
    }
}
