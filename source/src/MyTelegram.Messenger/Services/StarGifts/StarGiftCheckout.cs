using MongoDB.Driver;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Services.StarGifts;

public sealed class StarGiftCheckout(
    IMongoDatabase mongoDatabase,
    IStarGiftPurchaseService starGiftPurchaseService,
    IStarGiftCollectibleService starGiftCollectibleService,
    IStarGiftAuctionService starGiftAuctionService)
{
    public static bool Handles(IInputInvoice invoice) => invoice is TInputInvoiceStarGift or TInputInvoiceStarGiftUpgrade or TInputInvoiceStarGiftPrepaidUpgrade
            or TInputInvoiceStarGiftDropOriginalDetails or TInputInvoiceStarGiftTransfer or TInputInvoiceStarGiftResale
            or TInputInvoiceStarGiftAuctionBid;

    /// <summary>
    /// Gift invoices: the form issued by getPaymentForm is consumed for the current price, then the
    /// purchase is settled by the gift services. A null result means the RPC answer is produced by
    /// the gift service message (wrapped in payments.paymentResult), which clients read the new
    /// collectible from. See https://corefork.telegram.org/api/gifts
    /// </summary>
    public async Task<IPaymentResult> PayAsync(IRequestInput input, long formId, IInputInvoice invoice)
    {
        long price;
        var ton = false;
        switch (invoice)
        {
            case TInputInvoiceStarGift g:
            {
                var recipient = await starGiftPurchaseService.ResolveRecipientAsync(input, g.Peer);
                price = starGiftPurchaseService.PriceOf(await starGiftPurchaseService.ValidateAsync(input, g, recipient), g);
                break;
            }
            case TInputInvoiceStarGiftUpgrade u:
                price = await starGiftCollectibleService.UpgradePriceAsync(input, u.Stargift);
                break;
            case TInputInvoiceStarGiftPrepaidUpgrade p:
                price = await starGiftCollectibleService.PrepaidUpgradePriceAsync(input, p.Peer, p.Hash);
                break;
            case TInputInvoiceStarGiftDropOriginalDetails d:
                price = await starGiftCollectibleService.DropOriginalDetailsPriceAsync(input, d.Stargift);
                break;
            case TInputInvoiceStarGiftResale r:
                (_, price, ton) = await starGiftCollectibleService.ResalePriceAsync(input, r.Slug, r.Ton);
                break;
            case TInputInvoiceStarGiftAuctionBid bid:
                price = await starGiftAuctionService.BidPriceAsync(input, bid);
                break;
            case TInputInvoiceStarGiftTransfer transfer:
                price = await starGiftCollectibleService.TransferPriceAsync(input, transfer.Stargift);
                break;
            default:
                RpcErrors.RpcErrors400.BotInvoiceInvalid.ThrowRpcError();
                return null!;
        }

        await StarGiftPaymentForms.ConsumeAsync(mongoDatabase, input.UserId, formId, invoice, price, ton ? "TON" : "XTR");
        try
        {
            IUpdates? updates = invoice switch
            {
                TInputInvoiceStarGift g => (await starGiftPurchaseService.SendAsync(input, g) as TPaymentResult)?.Updates,
                TInputInvoiceStarGiftUpgrade u => await starGiftCollectibleService.UpgradeAsync(input, u.Stargift, u.KeepOriginalDetails, viaPaymentForm: true),
                TInputInvoiceStarGiftPrepaidUpgrade p => await starGiftCollectibleService.PrepayUpgradeAsync(input, p.Peer, p.Hash),
                TInputInvoiceStarGiftDropOriginalDetails d => await starGiftCollectibleService.DropOriginalDetailsAsync(input, d.Stargift),
                TInputInvoiceStarGiftTransfer t => await starGiftCollectibleService.TransferAsync(input, t.Stargift, t.ToId, viaPaymentForm: true, quotedFee: price),
                TInputInvoiceStarGiftResale r => await starGiftCollectibleService.BuyResaleAsync(input, r.Slug, r.Ton, r.ToId, price, ton),
                TInputInvoiceStarGiftAuctionBid bid => (await starGiftAuctionService.PlaceBidAsync(input, bid) as TPaymentResult)?.Updates,
                _ => null
            };

            return updates == null ? null! : new TPaymentResult { Updates = updates };
        }
        catch (RpcException ex) when (ex.RpcError.Message == "BALANCE_TOO_LOW")
        {
            await StarGiftPaymentForms.ReleaseAsync(mongoDatabase, formId);
            throw;
        }
    }
}
