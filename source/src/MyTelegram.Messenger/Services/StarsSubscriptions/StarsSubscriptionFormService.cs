using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.StarsSubscriptions;

/// <summary>
/// A subscription payment form handed to one user: <c>chatInvite.subscription_form_id</c>, or the
/// <c>form_id</c> of a <c>payments.getPaymentForm</c> for a paid invite link or a bot subscription invoice.
/// It pins the price the user was shown, so <c>payments.sendStarsForm</c> can tell a stale form
/// (<c>FORM_EXPIRED</c>) and a changed price (<c>STARS_FORM_AMOUNT_MISMATCH</c>) apart from a valid one.
/// See https://corefork.telegram.org/api/subscriptions and https://corefork.telegram.org/method/payments.sendStarsForm
/// </summary>
public class StarsSubscriptionFormDocument
{
    [BsonId]
    public long FormId { get; set; }

    public long UserId { get; set; }

    /// <summary>The paid invite link the form sells, for channel subscriptions.</summary>
    public string? InviteHash { get; set; }

    /// <summary>The bot invoice slug the form sells, for bot subscriptions.</summary>
    public string? InvoiceSlug { get; set; }

    public long Amount { get; set; }

    public int Period { get; set; }

    /// <summary>Unix seconds.</summary>
    public long Date { get; set; }

    /// <summary>Only for the TTL index that sweeps old forms.</summary>
    public DateTime CreatedAt { get; set; }
}

public interface IStarsSubscriptionFormService
{
    /// <summary>Issues a form for the paid invite link <paramref name="inviteHash"/>.</summary>
    Task<long> IssueForInviteAsync(long userId, string inviteHash, long amount, int period);

    /// <summary>Issues a form for the bot subscription invoice <paramref name="invoiceSlug"/>.</summary>
    Task<long> IssueForInvoiceAsync(long userId, string invoiceSlug, long amount, int period);

    /// <summary>
    /// Throws <c>FORM_ID_EMPTY</c>, <c>FORM_EXPIRED</c> (unknown, older than
    /// <see cref="StarsSubscriptionFormService.Lifetime"/>, someone else's, or issued for another link)
    /// or <c>STARS_FORM_AMOUNT_MISMATCH</c> (the price changed since the form was issued).
    /// </summary>
    Task ValidateForInviteAsync(long formId, long userId, string inviteHash, long currentAmount);

    /// <inheritdoc cref="ValidateForInviteAsync"/>
    Task ValidateForInvoiceAsync(long formId, long userId, string invoiceSlug, long currentAmount);
}

/// <inheritdoc />
public sealed class StarsSubscriptionFormService(IMongoDatabase mongoDatabase)
    : IStarsSubscriptionFormService, ITransientDependency
{
    public const string CollectionName = "stars-subscription-forms";

    /// <summary>"The form was generated more than 10 minutes ago and has expired" (payments.sendStarsForm).</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    // Kept past their lifetime only so the sweep is cheap; validity is decided by Date.
    private static readonly TimeSpan Retention = TimeSpan.FromDays(1);

    private static int _indexEnsured;

    private IMongoCollection<StarsSubscriptionFormDocument> Collection =>
        mongoDatabase.GetCollection<StarsSubscriptionFormDocument>(CollectionName);

    public Task<long> IssueForInviteAsync(long userId, string inviteHash, long amount, int period) =>
        IssueAsync(new StarsSubscriptionFormDocument { UserId = userId, InviteHash = inviteHash, Amount = amount, Period = period });

    public Task<long> IssueForInvoiceAsync(long userId, string invoiceSlug, long amount, int period) =>
        IssueAsync(new StarsSubscriptionFormDocument { UserId = userId, InvoiceSlug = invoiceSlug, Amount = amount, Period = period });

    public async Task ValidateForInviteAsync(long formId, long userId, string inviteHash, long currentAmount)
    {
        var form = await FindAsync(formId, userId);
        Validate(form?.InviteHash == inviteHash ? form : null, currentAmount);
    }

    public async Task ValidateForInvoiceAsync(long formId, long userId, string invoiceSlug, long currentAmount)
    {
        var form = await FindAsync(formId, userId);
        Validate(form?.InvoiceSlug == invoiceSlug ? form : null, currentAmount);
    }

    private async Task<long> IssueAsync(StarsSubscriptionFormDocument document)
    {
        await EnsureIndexAsync();
        document.FormId = Random.Shared.NextInt64(1, long.MaxValue);
        document.Date = DateTime.UtcNow.ToTimestamp();
        document.CreatedAt = DateTime.UtcNow;
        await Collection.InsertOneAsync(document);

        return document.FormId;
    }

    private async Task<StarsSubscriptionFormDocument?> FindAsync(long formId, long userId)
    {
        if (formId == 0)
        {
            RpcErrors.RpcErrors400.FormIdEmpty.ThrowRpcError();
        }

        // Matched on the account too: another user's form id is not this user's form.
        return await Collection.Find(x => x.FormId == formId && x.UserId == userId).FirstOrDefaultAsync();
    }

    private static void Validate(StarsSubscriptionFormDocument? form, long currentAmount)
    {
        if (form == null || form.Date + (long)Lifetime.TotalSeconds < DateTime.UtcNow.ToTimestamp())
        {
            RpcErrors.RpcErrors400.FormExpired.ThrowRpcError();
        }

        if (form!.Amount != currentAmount)
        {
            RpcErrors.RpcErrors406.StarsFormAmountMismatch.ThrowRpcError();
        }
    }

    private async Task EnsureIndexAsync()
    {
        if (Interlocked.Exchange(ref _indexEnsured, 1) == 1)
        {
            return;
        }

        await Collection.Indexes.CreateOneAsync(new CreateIndexModel<StarsSubscriptionFormDocument>(
            Builders<StarsSubscriptionFormDocument>.IndexKeys.Ascending(x => x.CreatedAt),
            new CreateIndexOptions { ExpireAfter = Retention }));
    }
}
