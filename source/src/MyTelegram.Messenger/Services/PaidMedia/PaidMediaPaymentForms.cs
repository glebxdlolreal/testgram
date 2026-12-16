using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.PaidMedia;

/// <summary>
/// One-shot payment form for a <see cref="PaidMediaDocument"/>.
/// <c>payments.getPaymentForm</c> issues the form with the current price;
/// <c>payments.sendStarsForm</c> / <c>payments.sendPaymentForm</c> must submit it within 10 minutes,
/// once, while the price still matches.
/// See https://corefork.telegram.org/api/paid-media and https://corefork.telegram.org/api/payments
/// </summary>
[BsonIgnoreExtraElements]
public sealed class PaidMediaPaymentFormDocument
{
    [BsonId]
    public long FormId { get; set; }
    public long UserId { get; set; }
    public string PaidMediaId { get; set; } = string.Empty;
    public long StarsAmount { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool Used { get; set; }
}

public static class PaidMediaPaymentForms
{
    public const string CollectionName = "paid-media-payment-forms";
    internal static string PremiumGift(long recipientId, int months) => $"premium-gift:{recipientId}:{months}";
    internal static string BusinessTransfer(long botId) => $"business-transfer:{botId}";
    public const int FormTtlSeconds = 600; // 10 minutes per payments.sendStarsForm FORM_EXPIRED spec

    private static bool _indexed;

    private static async Task<IMongoCollection<PaidMediaPaymentFormDocument>> CollectionAsync(IMongoDatabase db)
    {
        var col = db.GetCollection<PaidMediaPaymentFormDocument>(CollectionName);
        if (!_indexed)
        {
            try
            {
                await col.Indexes.CreateOneAsync(new CreateIndexModel<PaidMediaPaymentFormDocument>(
                    Builders<PaidMediaPaymentFormDocument>.IndexKeys.Ascending(d => d.ExpiresAt),
                    new CreateIndexOptions { ExpireAfter = TimeSpan.FromHours(1) }));
                _indexed = true;
            }
            catch
            {
                // Ignore index-creation failures on mocked/in-memory test databases.
            }
        }

        return col;
    }

    public static async Task<long> IssueAsync(IMongoDatabase db, long userId, string paidMediaId, long starsAmount)
    {
        var col = await CollectionAsync(db);
        var formId = Random.Shared.NextInt64(1, long.MaxValue);
        await col.InsertOneAsync(new PaidMediaPaymentFormDocument
        {
            FormId = formId,
            UserId = userId,
            PaidMediaId = paidMediaId,
            StarsAmount = starsAmount,
            ExpiresAt = DateTime.UtcNow.AddSeconds(FormTtlSeconds),
            Used = false
        });
        return formId;
    }

    /// <summary>
    /// Validates and atomically claims a one-shot payment form before any Stars are moved.
    /// </summary>
    public static async Task ConsumeAsync(
        IMongoDatabase db,
        long userId,
        long formId,
        string paidMediaId,
        long currentStarsAmount)
    {
        if (formId == 0)
        {
            RpcErrors.RpcErrors400.FormIdEmpty.ThrowRpcError();
        }

        var col = await CollectionAsync(db);
        var form = await col.Find(d => d.FormId == formId && d.UserId == userId).FirstOrDefaultAsync();
        if (form == null || form.PaidMediaId != paidMediaId || form.ExpiresAt < DateTime.UtcNow)
        {
            RpcErrors.RpcErrors400.FormExpired.ThrowRpcError();
        }

        if (form!.StarsAmount != currentStarsAmount)
        {
            RpcErrors.RpcErrors406.StarsFormAmountMismatch.ThrowRpcError();
        }

        if (form.Used)
        {
            RpcErrors.RpcErrors400.FormSubmitDuplicate.ThrowRpcError();
        }

        var now = DateTime.UtcNow;
        var claimed = await col.UpdateOneAsync(
            d => d.FormId == formId && d.UserId == userId && !d.Used && d.ExpiresAt > now,
            Builders<PaidMediaPaymentFormDocument>.Update.Set(d => d.Used, true));
        if (claimed.ModifiedCount == 0)
        {
            if (form.ExpiresAt <= now) RpcErrors.RpcErrors400.FormExpired.ThrowRpcError();
            RpcErrors.RpcErrors400.FormSubmitDuplicate.ThrowRpcError();
        }
    }

    internal static async Task ConsumeAndDebitAsync(IMongoDatabase db, long userId, long formId, string key, long price)
    {
        await ConsumeAsync(db, userId, formId, key, price);
        if (!await Handlers.LatestLayer.Payments.StarsBalanceHelper.TryDebitAsync(db, userId, price))
        {
            await ReleaseAsync(db, formId);
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
        }
    }

    /// <summary>
    /// Releases a claimed form when the checkout fails (for example, <c>BALANCE_TOO_LOW</c>),
    /// so the caller can top up and retry with the same form while it has not expired.
    /// </summary>
    public static async Task ReleaseAsync(IMongoDatabase db, long formId)
    {
        if (formId == 0)
        {
            return;
        }

        var col = await CollectionAsync(db);
        await col.UpdateOneAsync(
            d => d.FormId == formId,
            Builders<PaidMediaPaymentFormDocument>.Update.Set(d => d.Used, false));
    }
}
