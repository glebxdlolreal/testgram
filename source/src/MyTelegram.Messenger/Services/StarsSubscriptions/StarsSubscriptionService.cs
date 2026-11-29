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
    /// <c>{userId}-{peerId}</c>: a user holds at most one subscription per channel.
    /// </summary>
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public string Id { get; set; } = string.Empty;

    public long UserId { get; set; }
    public long PeerId { get; set; }
    public string InviteHash { get; set; } = string.Empty;

    /// <summary>
    /// Set for a bot subscription, where <see cref="PeerId"/> is the bot rather than a channel.
    /// The channel renewal worker skips these: renewing one would credit channel revenue for a bot.
    /// See https://corefork.telegram.org/api/subscriptions#bot-subscriptions
    /// </summary>
    public bool Bot { get; set; }

    /// <summary>
    /// For a bot subscription, the charge that started it — what the bot quotes to
    /// <c>payments.botCancelStarsSubscription</c>.
    /// </summary>
    public string? ChargeId { get; set; }

    /// <summary>Billing period in seconds.</summary>
    public int Period { get; set; }

    /// <summary>Stars charged per <see cref="Period"/>.</summary>
    public long Amount { get; set; }

    /// <summary>When the currently paid-for period ends.</summary>
    public int UntilDate { get; set; }

    /// <summary>Set when the user turned off auto-renewal; the current period still runs out.</summary>
    public bool Canceled { get; set; }

    /// <summary>Set when the channel admin, rather than the user, ended the subscription.</summary>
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
}

public interface IStarsSubscriptionService
{
    /// <summary>
    /// The user's subscription to <paramref name="peerId"/> whose paid-for period has not run out
    /// yet, or null. Cancelled subscriptions stay active until <see cref="StarsSubscriptionDocument.UntilDate"/>.
    /// </summary>
    Task<StarsSubscriptionDocument?> GetActiveSubscriptionAsync(long userId, long peerId);

    Task<StarsSubscriptionDocument?> GetSubscriptionAsync(long userId, long peerId);

    Task<StarsSubscriptionDocument?> GetSubscriptionByIdAsync(long userId, string subscriptionId);

    Task<IReadOnlyList<StarsSubscriptionDocument>> GetSubscriptionsAsync(long userId);

    /// <summary>
    /// Charges one period: debits the buyer's stars, credits the channel's revenue balance, writes
    /// the ledger entry and extends the subscription. Returns null when the balance is too low, in
    /// which case nothing was moved.
    /// </summary>
    Task<StarsSubscriptionDocument?> ChargeAsync(long userId,
        long peerId,
        string inviteHash,
        int period,
        long amount,
        string? channelTitle);

    Task SetCanceledAsync(long userId, string subscriptionId, bool canceled);

    /// <summary>
    /// Records the bot subscription an already settled subscription invoice started, or extends the
    /// existing one by another period. The stars have already moved in the checkout, so nothing is
    /// charged here.
    /// </summary>
    Task RecordBotSubscriptionAsync(long userId, long botId, string chargeId, int period, long amount, string? title);

    /// <summary>The bot subscription behind <paramref name="chargeId"/>, scoped to that bot and buyer.</summary>
    Task<StarsSubscriptionDocument?> GetBotSubscriptionByChargeAsync(long botId, long userId, string chargeId);

    /// <summary>
    /// Ends (or restores) a bot subscription on the bot's initiative. Distinct from
    /// <see cref="SetCanceledAsync"/>, which records the user turning auto renewal off.
    /// </summary>
    Task SetBotCanceledAsync(string subscriptionId, bool botCanceled);

    /// <summary>
    /// Subscriptions with auto-renewal still on whose paid period ends no later than
    /// <paramref name="untilDateBefore"/>: the ones the renewal worker has to warn about or charge.
    /// </summary>
    Task<IReadOnlyList<StarsSubscriptionDocument>> GetRenewableAsync(int untilDateBefore, int limit);

    /// <summary>
    /// Records that the low balance warning for <paramref name="untilDate"/> has been sent.
    /// </summary>
    Task MarkLowBalanceWarningSentAsync(string subscriptionId, int untilDate);

    /// <summary>
    /// Records that a failed renewal of the period ending at <paramref name="untilDate"/> has been
    /// reported to the user.
    /// </summary>
    Task MarkRenewalFailureReportedAsync(string subscriptionId, int untilDate);

    /// <summary>
    /// Takes a <paramref name="leaseSeconds"/> long lease on renewing the period that ends at
    /// <paramref name="untilDate"/>. Returns false when the subscription has meanwhile been
    /// renewed or another worker is already charging it.
    /// </summary>
    Task<bool> TryClaimRenewalAsync(string subscriptionId, int untilDate, int now, int leaseSeconds);
}

public class StarsSubscriptionService(IMongoDatabase database, IObjectMessageSender objectMessageSender) : IStarsSubscriptionService, ITransientDependency
{
    public const string CollectionName = "star-subscriptions";

    private IMongoCollection<StarsSubscriptionDocument> Collection =>
        database.GetCollection<StarsSubscriptionDocument>(CollectionName);

    public static string BuildId(long userId, long peerId) => $"{userId}-{peerId}";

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

    public async Task<IReadOnlyList<StarsSubscriptionDocument>> GetSubscriptionsAsync(long userId)
    {
        return await Collection.Find(x => x.UserId == userId).SortByDescending(x => x.UntilDate).ToListAsync();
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

        await ChannelRevenueHelper.CreditAsync(database,
            peerId,
            ChannelRevenueHelper.StarsCurrency,
            amount,
            sourceUserId: userId,
            title: channelTitle,
            description: "Channel subscription");

        await StarsBalanceHelper.AddTransactionAsync(database,
            userId,
            -amount,
            peerChannelId: peerId,
            title: channelTitle,
            description: "Channel subscription",
            subscriptionId: BuildId(userId, peerId),
            subscriptionPeriod: period);
        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, database, userId);

        var now = DateTime.UtcNow.ToTimestamp();
        var existing = await GetSubscriptionAsync(userId, peerId);

        // Renewing before the current period runs out extends it; renewing afterwards (or buying
        // for the first time) starts a fresh period from now.
        var untilDate = existing is { } e && e.UntilDate > now
            ? e.UntilDate + period
            : now + period;

        var document = new StarsSubscriptionDocument
        {
            Id = BuildId(userId, peerId),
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

    public Task SetCanceledAsync(long userId, string subscriptionId, bool canceled)
    {
        return Collection.UpdateOneAsync(
            x => x.Id == subscriptionId && x.UserId == userId,
            Builders<StarsSubscriptionDocument>.Update.Set(x => x.Canceled, canceled));
    }

    public async Task RecordBotSubscriptionAsync(long userId, long botId, string chargeId, int period, long amount, string? title)
    {
        var now = DateTime.UtcNow.ToTimestamp();
        var existing = await GetSubscriptionAsync(userId, botId);

        // Paying again before the current period runs out extends it; paying afterwards (or for the
        // first time) starts a fresh period from now — same rule as channel subscriptions.
        var untilDate = existing is { UntilDate: var end } && end > now ? end + period : now + period;

        var document = new StarsSubscriptionDocument
        {
            Id = BuildId(userId, botId),
            UserId = userId,
            PeerId = botId,
            Bot = true,
            ChargeId = chargeId,
            InviteHash = string.Empty,
            Period = period,
            Amount = amount,
            UntilDate = untilDate,
            Canceled = false,
            BotCanceled = false,
            Date = existing?.Date ?? now
        };

        await Collection.ReplaceOneAsync(x => x.Id == document.Id, document, new ReplaceOptions { IsUpsert = true });
    }

    public Task<StarsSubscriptionDocument?> GetBotSubscriptionByChargeAsync(long botId, long userId, string chargeId)
    {
        return Collection
            .Find(x => x.Bot && x.PeerId == botId && x.UserId == userId && x.ChargeId == chargeId)
            .FirstOrDefaultAsync()!;
    }

    public Task SetBotCanceledAsync(string subscriptionId, bool botCanceled)
    {
        return Collection.UpdateOneAsync(
            x => x.Id == subscriptionId,
            Builders<StarsSubscriptionDocument>.Update.Set(x => x.BotCanceled, botCanceled));
    }

    public async Task<IReadOnlyList<StarsSubscriptionDocument>> GetRenewableAsync(int untilDateBefore, int limit)
    {
        // Bot subscriptions are excluded on purpose: this worker charges for a channel and credits
        // channel revenue, which is the wrong ledger entirely for a bot.
        return await Collection
            .Find(x => !x.Bot && !x.Canceled && !x.BotCanceled && x.UntilDate <= untilDateBefore)
            .SortBy(x => x.UntilDate)
            .Limit(limit)
            .ToListAsync();
    }

    public Task MarkLowBalanceWarningSentAsync(string subscriptionId, int untilDate)
    {
        return Collection.UpdateOneAsync(
            x => x.Id == subscriptionId,
            Builders<StarsSubscriptionDocument>.Update.Set(x => x.LowBalanceWarningUntilDate, untilDate));
    }

    public Task MarkRenewalFailureReportedAsync(string subscriptionId, int untilDate)
    {
        return Collection.UpdateOneAsync(
            x => x.Id == subscriptionId,
            Builders<StarsSubscriptionDocument>.Update.Set(x => x.RenewalFailedUntilDate, untilDate));
    }

    public async Task<bool> TryClaimRenewalAsync(string subscriptionId, int untilDate, int now, int leaseSeconds)
    {
        // The filter also pins UntilDate: a subscription another worker has already renewed no
        // longer matches, so the charge cannot run twice for the same period.
        var result = await Collection.UpdateOneAsync(
            x => x.Id == subscriptionId
                 && x.UntilDate == untilDate
                 && x.RenewalAttemptDate <= now - leaseSeconds,
            Builders<StarsSubscriptionDocument>.Update.Set(x => x.RenewalAttemptDate, now));

        return result.ModifiedCount > 0;
    }
}
