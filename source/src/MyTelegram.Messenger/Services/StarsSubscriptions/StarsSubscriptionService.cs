using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Services.Services;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;

namespace MyTelegram.Messenger.Services.StarsSubscriptions;

/// <summary>
/// A user's Telegram Star subscription to a channel, bought through a paid invite link.
/// See https://corefork.telegram.org/api/invites#paid-invite-links
/// </summary>
public class StarsSubscriptionDocument
{
    /// <summary>
    /// <c>{userId}-{channelId}</c> for a channel (a user holds at most one subscription per channel), and
    /// <c>{userId}-{botId}-{chargeId}</c> for a bot: every paid subscription invoice starts a subscription
    /// of its own, so one user may hold several concurrent ones for the same bot.
    /// See https://corefork.telegram.org/api/subscriptions#bot-subscriptions
    /// </summary>
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public string Id { get; set; } = string.Empty;

    public long UserId { get; set; }
    public long PeerId { get; set; }
    public string InviteHash { get; set; } = string.Empty;

    /// <summary>
    /// Set for a bot subscription, where <see cref="PeerId"/> is the bot rather than a channel.
    /// </summary>
    public bool Bot { get; set; }

    /// <summary>
    /// For a bot subscription, the charge that started it — what the bot quotes to
    /// <c>payments.botCancelStarsSubscription</c>.
    /// </summary>
    public string? ChargeId { get; set; }

    /// <summary>For a bot subscription, the slug of the invoice it was bought through (<c>starsSubscription.invoice_slug</c>).</summary>
    public string? InvoiceSlug { get; set; }

    /// <summary>Original bytes from checkout, independent of later changes to the invoice link.</summary>
    [BsonIgnoreIfNull]
    public byte[]? InvoicePayload { get; set; }

    /// <summary>For a bot subscription, the invoice title (<c>starsSubscription.title</c>).</summary>
    public string? Title { get; set; }

    /// <summary>For a bot subscription, the serialized invoice photo (<c>starsSubscription.photo</c>).</summary>
    public byte[]? Photo { get; set; }

    /// <summary>Billing period in seconds.</summary>
    public int Period { get; set; }

    /// <summary>Stars charged per <see cref="Period"/>.</summary>
    public long Amount { get; set; }

    /// <summary>When the currently paid-for period ends.</summary>
    public int UntilDate { get; set; }

    /// <summary>Set when auto-renewal is off; the current period still runs out.</summary>
    public bool Canceled { get; set; }

    /// <summary>
    /// Set when the bot ended the subscription with <c>payments.botCancelStarsSubscription</c>: the user
    /// cannot turn renewal back on until the bot restores it.
    /// </summary>
    public bool BotCanceled { get; set; }

    /// <summary>First purchase date.</summary>
    public int Date { get; set; }

    /// <summary>
    /// The <see cref="UntilDate"/> the "your balance is too low" warning was last sent for, so the
    /// renewal worker warns once per period instead of once per poll.
    /// </summary>
    public int LowBalanceWarningUntilDate { get; set; }

    /// <summary>
    /// The <see cref="UntilDate"/> a failed renewal was last reported for. Renewal keeps being
    /// retried while the grace period runs, but the user is only told about it once.
    /// </summary>
    public int RenewalFailedUntilDate { get; set; }

    /// <summary>
    /// When a renewal of the current period was last attempted. Acts as a short lease so two
    /// command servers running the renewal worker cannot charge the same period twice.
    /// </summary>
    public int RenewalAttemptDate { get; set; }

    /// <summary>
    /// The <see cref="UntilDate"/> whose lapse has been acted on (the subscriber was removed from the
    /// channel), so a lapsed subscription is handled once.
    /// </summary>
    public int ExpiredHandledUntilDate { get; set; }
}

/// <summary>Subscriptions whose renewal the current Star balance cannot cover.</summary>
/// <param name="Ids">Subscriptions to flag with <c>starsSubscription.missing_balance</c>.</param>
/// <param name="MissingAmount">Stars to buy so that all of them renew: <c>subscriptions_missing_balance</c>.</param>
public sealed record StarsSubscriptionShortfall(IReadOnlySet<string> Ids, long MissingAmount);

public interface IStarsSubscriptionService
{
    /// <summary>
    /// The user's subscription to the channel <paramref name="peerId"/> whose paid-for period has not run out
    /// yet, or null. Cancelled subscriptions stay active until <see cref="StarsSubscriptionDocument.UntilDate"/>.
    /// </summary>
    Task<StarsSubscriptionDocument?> GetActiveSubscriptionAsync(long userId, long peerId);

    Task<StarsSubscriptionDocument?> GetSubscriptionAsync(long userId, long peerId);

    Task<StarsSubscriptionDocument?> GetSubscriptionByIdAsync(long userId, string subscriptionId);

    Task<StarsSubscriptionDocument?> GetByIdAsync(string subscriptionId);

    Task<IReadOnlyList<StarsSubscriptionDocument>> GetSubscriptionsAsync(long userId);

    /// <summary>
    /// One page of the user's subscriptions, latest period end first. <paramref name="offset"/> is the
    /// <c>subscriptions_next_offset</c> of the previous page; the returned offset is null on the last page.
    /// </summary>
    Task<(IReadOnlyList<StarsSubscriptionDocument> Items, string? NextOffset)> GetPageAsync(long userId,
        string? offset, int limit, Func<StarsSubscriptionDocument, bool>? filter = null);

    /// <summary>
    /// Charges one period of a channel subscription: debits the buyer's stars, credits the channel's
    /// revenue balance, writes the ledger entries and extends the subscription. Returns null when the
    /// balance is too low, in which case nothing was moved.
    /// </summary>
    Task<StarsSubscriptionDocument?> ChargeAsync(long userId,
        long peerId,
        string inviteHash,
        int period,
        long amount,
        string? channelTitle);

    Task SetCanceledAsync(long userId, string subscriptionId, bool canceled);

    /// <summary>
    /// Records the bot subscription a just settled subscription invoice started. The stars have
    /// already moved in the checkout, so nothing is charged here.
    /// </summary>
    Task<StarsSubscriptionDocument> RecordBotSubscriptionAsync(long userId, long botId, string chargeId, int period,
        long amount, string? title, byte[]? photo, string? invoiceSlug, byte[] invoicePayload);

    /// <summary>Moves a renewed subscription's period end to <paramref name="untilDate"/>.</summary>
    Task ExtendAsync(string subscriptionId, int untilDate);

    /// <summary>The bot subscription behind <paramref name="chargeId"/>, scoped to that bot and buyer.</summary>
    Task<StarsSubscriptionDocument?> GetBotSubscriptionByChargeAsync(long botId, long userId, string chargeId);

    /// <summary>
    /// <c>payments.botCancelStarsSubscription</c>: cancelling also turns renewal off; restoring only lifts
    /// the bot's veto, so the user may turn renewal back on themselves.
    /// </summary>
    Task SetBotCanceledAsync(string subscriptionId, bool botCanceled);

    /// <summary>
    /// Subscriptions with auto-renewal still on whose paid period ends in
    /// [<paramref name="untilDateAfter"/>, <paramref name="untilDateBefore"/>]: the ones the renewal
    /// worker has to warn about or charge.
    /// </summary>
    Task<IReadOnlyList<StarsSubscriptionDocument>> GetRenewableAsync(int untilDateAfter, int untilDateBefore, int limit);

    /// <summary>
    /// Channel subscriptions that have lapsed for good and were not acted on yet: cancelled ones once
    /// their period ended, others once renewal has been retried for <paramref name="retryWindow"/>.
    /// </summary>
    Task<IReadOnlyList<StarsSubscriptionDocument>> GetLapsedChannelSubscriptionsAsync(int now, int retryWindow, int limit);

    Task MarkLapseHandledAsync(string subscriptionId, int untilDate);

    Task MarkLowBalanceWarningSentAsync(string subscriptionId, int untilDate);

    Task MarkRenewalFailureReportedAsync(string subscriptionId, int untilDate);

    /// <summary>
    /// Takes a <paramref name="leaseSeconds"/> long lease on renewing the period that ends at
    /// <paramref name="untilDate"/>. Returns false when the subscription has meanwhile been
    /// renewed or another worker is already charging it.
    /// </summary>
    Task<bool> TryClaimRenewalAsync(string subscriptionId, int untilDate, int now, int leaseSeconds);
}

public class StarsSubscriptionService(IMongoDatabase database, IObjectMessageSender objectMessageSender,
    IBotUpdatesSender botUpdatesSender) : IStarsSubscriptionService, ITransientDependency
{
    public const string CollectionName = "star-subscriptions";

    /// <summary>
    /// How long before a renewal a subscription the balance cannot pay for counts as expiring: it is then
    /// reported with <c>missing_balance</c> and raises <c>STARS_SUBSCRIPTION_LOW_BALANCE</c>.
    /// </summary>
    public const int ExpiringLeadTime = 3 * 24 * 60 * 60;

    /// <summary>
    /// How long after the period ran out renewal keeps being retried, so a user who tops up late
    /// still keeps the subscription instead of having to buy it again.
    /// </summary>
    public const int RenewalRetryWindow = 3 * 24 * 60 * 60;

    private IMongoCollection<StarsSubscriptionDocument> Collection =>
        database.GetCollection<StarsSubscriptionDocument>(CollectionName);

    public static string BuildId(long userId, long peerId) => $"{userId}-{peerId}";

    public static string BuildBotId(long userId, long botId, string chargeId) => $"{userId}-{botId}-{chargeId}";

    /// <summary>
    /// Which of <paramref name="subscriptions"/> the balance cannot renew: those with renewal on whose
    /// period ends within <see cref="ExpiringLeadTime"/>, or ended within the retry window, taken in
    /// renewal order until the balance runs out.
    /// See https://corefork.telegram.org/api/subscriptions#managing-subscriptions
    /// </summary>
    public static StarsSubscriptionShortfall GetShortfall(IEnumerable<StarsSubscriptionDocument> subscriptions,
        long balance, int now)
    {
        var due = subscriptions
            .Where(p => !p.Canceled && !p.BotCanceled &&
                        p.UntilDate <= now + ExpiringLeadTime && p.UntilDate > now - RenewalRetryWindow)
            .OrderBy(p => p.UntilDate)
            .ThenBy(p => p.Id, StringComparer.Ordinal)
            .ToList();

        var ids = new HashSet<string>();
        long needed = 0;
        foreach (var subscription in due)
        {
            needed += subscription.Amount;
            if (needed > balance)
            {
                ids.Add(subscription.Id);
            }
        }

        return new StarsSubscriptionShortfall(ids, Math.Max(0, needed - balance));
    }

    public async Task<StarsSubscriptionDocument?> GetActiveSubscriptionAsync(long userId, long peerId)
    {
        var subscription = await GetSubscriptionAsync(userId, peerId);

        return subscription is { } s && s.UntilDate > DateTime.UtcNow.ToTimestamp() ? s : null;
    }

    public Task<StarsSubscriptionDocument?> GetSubscriptionAsync(long userId, long peerId)
    {
        return Collection.Find(x => x.Id == BuildId(userId, peerId)).FirstOrDefaultAsync()!;
    }

    public Task<StarsSubscriptionDocument?> GetSubscriptionByIdAsync(long userId, string subscriptionId)
    {
        return Collection.Find(x => x.Id == subscriptionId && x.UserId == userId).FirstOrDefaultAsync()!;
    }

    public Task<StarsSubscriptionDocument?> GetByIdAsync(string subscriptionId)
    {
        return Collection.Find(x => x.Id == subscriptionId).FirstOrDefaultAsync()!;
    }

    public async Task<IReadOnlyList<StarsSubscriptionDocument>> GetSubscriptionsAsync(long userId)
    {
        return await Collection.Find(x => x.UserId == userId).SortByDescending(x => x.UntilDate).ToListAsync();
    }

    public async Task<(IReadOnlyList<StarsSubscriptionDocument> Items, string? NextOffset)> GetPageAsync(
        long userId, string? offset, int limit, Func<StarsSubscriptionDocument, bool>? filter = null)
    {
        // A user holds few subscriptions, so the page is cut in memory; the offset names the last
        // item of the previous page by its position in the stable (until_date desc, id) order.
        var all = (await GetSubscriptionsAsync(userId))
            .Where(p => filter == null || filter(p))
            .OrderByDescending(p => p.UntilDate)
            .ThenBy(p => p.Id, StringComparer.Ordinal)
            .ToList();

        var start = 0;
        if (TryParseOffset(offset, out var untilDate, out var id))
        {
            start = all.FindIndex(p => p.UntilDate < untilDate ||
                                       (p.UntilDate == untilDate && string.CompareOrdinal(p.Id, id) > 0));
            if (start < 0)
            {
                start = all.Count;
            }
        }

        var page = all.Skip(start).Take(limit).ToList();
        var next = start + page.Count < all.Count && page.Count > 0 ? $"{page[^1].UntilDate}:{page[^1].Id}" : null;

        return (page, next);
    }

    private static bool TryParseOffset(string? offset, out int untilDate, out string id)
    {
        untilDate = 0;
        id = string.Empty;
        if (string.IsNullOrEmpty(offset))
        {
            return false;
        }

        var separator = offset.IndexOf(':');
        if (separator <= 0 || !int.TryParse(offset.AsSpan(0, separator), out untilDate))
        {
            return false;
        }

        id = offset[(separator + 1)..];
        return true;
    }

    public async Task<StarsSubscriptionDocument?> ChargeAsync(long userId,
        long peerId,
        string inviteHash,
        int period,
        long amount,
        string? channelTitle)
    {
        // Debit first: TryDebitAsync only succeeds when the balance already covers the amount, so a
        // failure here means nothing has moved and the caller can abort cleanly.
        if (!await StarsBalanceHelper.TryDebitAsync(database, userId, amount))
        {
            return null;
        }

        var subscriptionId = BuildId(userId, peerId);
        // Both sides of the charge share one transaction id, like every other Stars payment.
        var transactionId = StarsBalanceHelper.NewTransactionId();

        await ChannelRevenueHelper.CreditAsync(database,
            peerId,
            ChannelRevenueHelper.StarsCurrency,
            amount,
            sourceUserId: userId,
            title: channelTitle,
            description: "Channel subscription",
            transactionId: transactionId,
            subscriptionId: subscriptionId,
            subscriptionPeriod: period);

        await StarsBalanceHelper.AddTransactionAsync(database,
            userId,
            -amount,
            peerChannelId: peerId,
            title: channelTitle,
            description: "Channel subscription",
            transactionId: transactionId,
            subscriptionId: subscriptionId,
            subscriptionPeriod: period);
        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, database, userId);
        await BalancePushHelper.PushChannelRevenueStatusByLookupAsync(objectMessageSender, database, peerId, ChannelRevenueHelper.StarsCurrency);

        var now = DateTime.UtcNow.ToTimestamp();
        var existing = await GetSubscriptionAsync(userId, peerId);

        // Renewing before the current period runs out extends it; renewing afterwards (or buying
        // for the first time) starts a fresh period from now.
        var untilDate = existing is { } e && e.UntilDate > now
            ? e.UntilDate + period
            : now + period;

        var document = new StarsSubscriptionDocument
        {
            Id = subscriptionId,
            UserId = userId,
            PeerId = peerId,
            InviteHash = inviteHash,
            Period = period,
            Amount = amount,
            UntilDate = untilDate,
            Canceled = false,
            BotCanceled = false,
            Date = existing?.Date ?? now
        };

        await Collection.ReplaceOneAsync(x => x.Id == document.Id, document, new ReplaceOptions { IsUpsert = true });

        return document;
    }

    public async Task SetCanceledAsync(long userId, string subscriptionId, bool canceled)
    {
        var changed = await Collection.FindOneAndUpdateAsync(
            x => x.Id == subscriptionId && x.UserId == userId && x.Canceled != canceled && !x.BotCanceled,
            Builders<StarsSubscriptionDocument>.Update.Set(x => x.Canceled, canceled));
        if (changed is { Bot: true })
        {
            await NotifyBotAsync(changed, new TUpdateBotStarsSubscription { Canceled = canceled, Restored = !canceled });
        }
    }

    public async Task<StarsSubscriptionDocument> RecordBotSubscriptionAsync(long userId, long botId, string chargeId,
        int period, long amount, string? title, byte[]? photo, string? invoiceSlug, byte[] invoicePayload)
    {
        var now = DateTime.UtcNow.ToTimestamp();
        var document = new StarsSubscriptionDocument
        {
            Id = BuildBotId(userId, botId, chargeId),
            UserId = userId,
            PeerId = botId,
            Bot = true,
            ChargeId = chargeId,
            InvoiceSlug = invoiceSlug,
            InvoicePayload = invoicePayload,
            Title = title,
            Photo = photo,
            InviteHash = string.Empty,
            Period = period,
            Amount = amount,
            UntilDate = now + period,
            Date = now
        };

        await Collection.ReplaceOneAsync(x => x.Id == document.Id, document, new ReplaceOptions { IsUpsert = true });

        return document;
    }

    public Task ExtendAsync(string subscriptionId, int untilDate)
    {
        return Collection.UpdateOneAsync(x => x.Id == subscriptionId,
            Builders<StarsSubscriptionDocument>.Update.Set(x => x.UntilDate, untilDate));
    }

    public Task<StarsSubscriptionDocument?> GetBotSubscriptionByChargeAsync(long botId, long userId, string chargeId)
    {
        return Collection
            .Find(x => x.Bot && x.PeerId == botId && x.UserId == userId && x.ChargeId == chargeId)
            .FirstOrDefaultAsync()!;
    }

    public Task SetBotCanceledAsync(string subscriptionId, bool botCanceled)
    {
        // "If not set, disables auto-renewal ... and prevents the user from reactivating"; restoring
        // "will allow the user to reactivate", which is the user's own call, so Canceled stays.
        var update = botCanceled
            ? Builders<StarsSubscriptionDocument>.Update.Set(x => x.BotCanceled, true).Set(x => x.Canceled, true)
            : Builders<StarsSubscriptionDocument>.Update.Set(x => x.BotCanceled, false);

        return Collection.UpdateOneAsync(x => x.Id == subscriptionId, update);
    }

    public async Task<IReadOnlyList<StarsSubscriptionDocument>> GetRenewableAsync(int untilDateAfter, int untilDateBefore, int limit)
    {
        // The lower bound keeps subscriptions that lapsed long ago from filling every batch.
        return await Collection
            .Find(x => !x.Canceled && !x.BotCanceled && x.UntilDate <= untilDateBefore && x.UntilDate >= untilDateAfter)
            .SortBy(x => x.UntilDate)
            .Limit(limit)
            .ToListAsync();
    }

    public async Task<IReadOnlyList<StarsSubscriptionDocument>> GetLapsedChannelSubscriptionsAsync(int now, int retryWindow, int limit)
    {
        var retryEnd = now - retryWindow;
        var documents = await Collection
            .Find(x => !x.Bot && x.UntilDate <= now &&
                       ((x.Canceled || x.BotCanceled) || x.UntilDate <= retryEnd))
            .SortBy(x => x.UntilDate)
            .ToListAsync();

        // ExpiredHandledUntilDate == UntilDate cannot be expressed as a field-to-field filter in the
        // typed driver API; the lapsed set is small, so it is filtered here.
        return documents.Where(x => x.ExpiredHandledUntilDate != x.UntilDate).Take(limit).ToList();
    }

    public Task MarkLapseHandledAsync(string subscriptionId, int untilDate)
    {
        return Collection.UpdateOneAsync(
            x => x.Id == subscriptionId,
            Builders<StarsSubscriptionDocument>.Update.Set(x => x.ExpiredHandledUntilDate, untilDate));
    }

    public Task MarkLowBalanceWarningSentAsync(string subscriptionId, int untilDate)
    {
        return Collection.UpdateOneAsync(
            x => x.Id == subscriptionId,
            Builders<StarsSubscriptionDocument>.Update.Set(x => x.LowBalanceWarningUntilDate, untilDate));
    }

    public async Task MarkRenewalFailureReportedAsync(string subscriptionId, int untilDate)
    {
        var changed = await Collection.FindOneAndUpdateAsync(
            x => x.Id == subscriptionId && x.UntilDate == untilDate && x.RenewalFailedUntilDate != untilDate
                 && !x.Canceled && !x.BotCanceled,
            Builders<StarsSubscriptionDocument>.Update.Set(x => x.RenewalFailedUntilDate, untilDate));
        if (changed is { Bot: true })
        {
            await NotifyBotAsync(changed, new TUpdateBotStarsSubscription { PaymentFailed = true });
        }
    }

    internal static async Task<byte[]?> OriginalPayloadAsync(IMongoDatabase database, StarsSubscriptionDocument subscription)
    {
        var payload = subscription.InvoicePayload;
        if (payload == null && !string.IsNullOrEmpty(subscription.ChargeId))
        {
            // Subscriptions created before the snapshot was added still have the original sale.
            payload = await database.GetCollection<StarsTransactionDocument>("star-transactions")
                .Find(x => x.UserId == subscription.PeerId && x.PeerUserId == subscription.UserId
                           && x.TransactionId == subscription.ChargeId && !x.Refund && x.BotPayload != null)
                .Project(x => x.BotPayload).FirstOrDefaultAsync();
        }
        return payload;
    }

    private async Task NotifyBotAsync(StarsSubscriptionDocument subscription, TUpdateBotStarsSubscription update)
    {
        var payload = await OriginalPayloadAsync(database, subscription);
        if (payload == null)
        {
            var invoice = await BotInvoiceHelper.FindBySlugAsync(database, subscription.InvoiceSlug);
            if (invoice == null || invoice.BotId != subscription.PeerId)
            {
                return;
            }
            payload = invoice.Payload;
        }

        update.UserId = subscription.UserId;
        update.Payload = payload;
        await botUpdatesSender.PushUpdateToBotAsync(subscription.PeerId, update);
    }

    public async Task<bool> TryClaimRenewalAsync(string subscriptionId, int untilDate, int now, int leaseSeconds)
    {
        // The filter also pins UntilDate: a subscription another worker has already renewed no
        // longer matches, so the charge cannot run twice for the same period.
        var result = await Collection.UpdateOneAsync(
            x => x.Id == subscriptionId && !x.Canceled && !x.BotCanceled
                 && x.UntilDate == untilDate
                 && x.RenewalAttemptDate <= now - leaseSeconds,
            Builders<StarsSubscriptionDocument>.Update.Set(x => x.RenewalAttemptDate, now));

        return result.ModifiedCount > 0;
    }
}
