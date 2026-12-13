using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.StarGifts;

/// <summary>
/// One-shot payment forms of the gift invoices (gift, upgrade, prepaid upgrade, transfer, resale,
/// drop original details). <c>payments.getPaymentForm</c> issues the form with the price it showed;
/// <c>payments.sendStarsForm</c> must quote it within ten minutes, once, for the same price.
/// See https://corefork.telegram.org/api/payments#22-getting-invoice-info-about-the-product
/// </summary>
public sealed class StarGiftPaymentFormDocument
{
    [BsonId] public long FormId { get; set; }
    public long UserId { get; set; }
    public string InvoiceKey { get; set; } = "";
    public long Amount { get; set; }
    public string Currency { get; set; } = "XTR";
    public DateTime ExpiresAt { get; set; }
    public bool Used { get; set; }
}

public static class StarGiftPaymentForms
{
    private const string CollectionName = "star-gift-payment-forms";
    private static bool _indexed;

    private static async Task<IMongoCollection<StarGiftPaymentFormDocument>> CollectionAsync(IMongoDatabase db)
    {
        var col = db.GetCollection<StarGiftPaymentFormDocument>(CollectionName);
        if (!_indexed)
        {
            await col.Indexes.CreateOneAsync(new CreateIndexModel<StarGiftPaymentFormDocument>(
                Builders<StarGiftPaymentFormDocument>.IndexKeys.Ascending(d => d.ExpiresAt),
                new CreateIndexOptions { ExpireAfter = TimeSpan.FromHours(1) }));
            _indexed = true;
        }

        return col;
    }

    public static string Key(IInputInvoice invoice) => invoice switch
    {
        TInputInvoiceStarGift g => $"gift:{g.GiftId}:{PeerKey(g.Peer)}:{g.IncludeUpgrade}",
        // Android can toggle original details after fetching the form without changing the price.
        TInputInvoiceStarGiftUpgrade u => $"upgrade:{SavedKey(u.Stargift)}",
        TInputInvoiceStarGiftPrepaidUpgrade p => $"prepaid:{PeerKey(p.Peer)}:{p.Hash}",
        TInputInvoiceStarGiftAuctionBid b => $"bid:{b.GiftId}:{b.BidAmount}:{b.UpdateBid}:{PeerKey(b.Peer)}",
        TInputInvoiceStarGiftTransfer t => $"transfer:{SavedKey(t.Stargift)}:{PeerKey(t.ToId)}",
        TInputInvoiceStarGiftResale r => $"resale:{r.Slug}:{r.Ton}:{PeerKey(r.ToId)}",
        TInputInvoiceStarGiftDropOriginalDetails d => $"drop:{SavedKey(d.Stargift)}",
        _ => invoice.GetType().Name
    };

    public static async Task<long> IssueAsync(IMongoDatabase db, long userId, IInputInvoice invoice, long amount, string currency = "XTR")
    {
        var col = await CollectionAsync(db);
        var formId = Random.Shared.NextInt64(1, long.MaxValue);
        await col.InsertOneAsync(new StarGiftPaymentFormDocument
        {
            FormId = formId,
            UserId = userId,
            InvoiceKey = Key(invoice),
            Amount = amount,
            Currency = currency,
            ExpiresAt = DateTime.UtcNow.AddSeconds(StarGiftLimits.PaymentFormTtlSeconds)
        });
        return formId;
    }

    /// <summary>Consumes the form, failing with the documented errors; returns the quoted amount.</summary>
    public static async Task ConsumeAsync(IMongoDatabase db, long userId, long formId, IInputInvoice invoice, long currentAmount, string currency = "XTR")
    {
        if (formId == 0)
        {
            RpcErrors.RpcErrors400.FormIdEmpty.ThrowRpcError();
        }

        var col = await CollectionAsync(db);
        var form = await col.Find(d => d.FormId == formId && d.UserId == userId).FirstOrDefaultAsync();
        if (form == null || form.InvoiceKey != Key(invoice) || form.ExpiresAt < DateTime.UtcNow)
        {
            RpcErrors.RpcErrors400.FormExpired.ThrowRpcError();
        }

        if (form!.Amount != currentAmount || form.Currency != currency)
        {
            RpcErrors.RpcErrors406.StarsFormAmountMismatch.ThrowRpcError();
        }

        var claimed = await col.UpdateOneAsync(d => d.FormId == formId && !d.Used && d.ExpiresAt > DateTime.UtcNow,
            Builders<StarGiftPaymentFormDocument>.Update.Set(d => d.Used, true));
        if (claimed.ModifiedCount == 0)
        {
            RpcErrors.RpcErrors400.FormSubmitDuplicate.ThrowRpcError();
        }
    }

    /// <summary>Gives a consumed form back when the payment it was used for failed.</summary>
    public static async Task ReleaseAsync(IMongoDatabase db, long formId)
    {
        var col = await CollectionAsync(db);
        await col.UpdateOneAsync(d => d.FormId == formId, Builders<StarGiftPaymentFormDocument>.Update.Set(d => d.Used, false));
    }

    private static string PeerKey(IInputPeer? peer) => peer switch
    {
        TInputPeerSelf => "self",
        TInputPeerUser u => $"u{u.UserId}",
        TInputPeerChannel c => $"c{c.ChannelId}",
        null => "-",
        _ => peer.GetType().Name
    };

    private static string SavedKey(IInputSavedStarGift gift) => gift switch
    {
        TInputSavedStarGiftUser u => $"m{u.MsgId}",
        TInputSavedStarGiftChat c => $"{PeerKey(c.Peer)}:{c.SavedId}",
        TInputSavedStarGiftSlug s => $"s{s.Slug}",
        _ => gift.GetType().Name
    };
}
