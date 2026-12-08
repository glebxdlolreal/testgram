using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.Giveaways;
using MyTelegram.Messenger.Services.Payments;

namespace MyTelegram.Messenger.Services.Premium;

/// <summary>
/// Premium bought through the App Store or Google Play (<c>payments.assignAppStoreTransaction</c> /
/// <c>payments.assignPlayMarketTransaction</c>).
/// </summary>
/// <remarks>
/// The store flow is "not available to third-party apps" and this server cannot check a receipt with
/// Apple or Google, so unverified store receipts are always refused with <c>PAYMENT_PROVIDER_INVALID</c>
/// after validating the request purpose.
/// See https://corefork.telegram.org/api/premium
/// </remarks>
public interface IPremiumStorePurchaseService
{
    Task SettleAsync(IRequestInput input, string platform, ReadOnlyMemory<byte> receipt, IInputStorePaymentPurpose? purpose,
        string? storeProduct);
}

/// <inheritdoc />
public sealed class PremiumStorePurchaseService(
    IOptions<PremiumOptions> premiumOptions,
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IPremiumPurchaseGate premiumPurchaseGate,
    IPurchasePricing purchasePricing,
    IGiveawayValidator? giveawayValidator = null) : IPremiumStorePurchaseService, ITransientDependency
{
    public async Task SettleAsync(IRequestInput input, string platform, ReadOnlyMemory<byte> receipt,
        IInputStorePaymentPurpose? purpose, string? storeProduct)
    {
        var premium = premiumOptions.Value;

        if (purpose is TInputStorePaymentGiftPremium gift)
        {
            var recipientUserId = gift.UserId is TInputUserSelf
                ? input.UserId
                : peerHelper.GetPeer(gift.UserId, input.UserId).PeerId;
            if (recipientUserId != input.UserId)
            {
                await PeerKindHelper.EnsureNotBotOrSystemAsync(queryProcessor, recipientUserId);
            }

            await premiumPurchaseGate.EnsureAllowedAsync(input.UserId, recipientUserId);

            // The purpose names the price, not the term; the term is the one sold at that price.
            var prices = await purchasePricing.ForUserAsync(input.UserId);
            var months = premium.GetPeriods()
                .FirstOrDefault(p => p.Gift && prices.Price(premium.GiftPrice(p.Months, 1)) == gift.Amount &&
                                     string.Equals(prices.Currency, gift.Currency, StringComparison.OrdinalIgnoreCase))
                ?.Months ?? 0;
            if (months == 0)
            {
                RpcErrors.RpcErrors400.MonthInvalid.ThrowRpcError();
            }

            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
            return;
        }

        if (purpose is TInputStorePaymentPremiumGiftCode giftCode)
        {
            if (giveawayValidator == null)
            {
                RpcErrors.RpcErrors400.InputPurposeInvalid.ThrowRpcError();
            }

            var validated = await giveawayValidator!.ValidatePremiumGiftCodeAsync(input, giftCode);
            await premiumPurchaseGate.EnsureAllowedAsync([input.UserId, .. validated.RecipientUserIds]);

            var prices = await purchasePricing.ForUserAsync(input.UserId);
            var quantity = validated.RecipientUserIds.Count;
            var months = premium.GetPeriods()
                .FirstOrDefault(p => p.Gift && prices.Price(premium.GiftPrice(p.Months, quantity)) == giftCode.Amount &&
                                     string.Equals(prices.Currency, giftCode.Currency, StringComparison.OrdinalIgnoreCase))
                ?.Months ?? (storeProduct != null ? MonthsFromStoreProduct(storeProduct) : 0);
            if (months <= 0 || premium.FindGift(months) == null)
            {
                RpcErrors.RpcErrors400.MonthInvalid.ThrowRpcError();
            }

            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
            return;
        }

        if (purpose is TInputStorePaymentPremiumGiveaway premiumGiveaway)
        {
            if (giveawayValidator == null)
            {
                RpcErrors.RpcErrors400.InputPurposeInvalid.ThrowRpcError();
            }

            await premiumPurchaseGate.EnsureAllowedAsync(input.UserId);

            var prices = await purchasePricing.ForUserAsync(input.UserId);
            var (months, winners) = ResolveGiveawayTermAndWinners(premium, prices, premiumGiveaway.Currency, premiumGiveaway.Amount);
            if (months <= 0 || winners <= 0)
            {
                RpcErrors.RpcErrors400.OptionInvalid.ThrowRpcError();
            }

            await giveawayValidator!.ValidatePremiumGiveawayAsync(input, premiumGiveaway, winners, months);
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
            return;
        }

        await premiumPurchaseGate.EnsureAllowedAsync(input.UserId);
        RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
    }

    /// <summary>
    /// The term of a store product id such as <c>org.telegram.telegramPremium.yearly</c> (the ids
    /// help.getPremiumPromo advertises); a monthly subscription when the id names no other term.
    /// </summary>
    public static int MonthsFromStoreProduct(string? storeProduct)
    {
        var product = storeProduct?.ToLowerInvariant() ?? string.Empty;
        if (product.Contains("biannual") || product.Contains("24"))
        {
            return 24;
        }

        if (product.Contains("yearly") || product.Contains("annual") || product.Contains("12"))
        {
            return 12;
        }

        if (product.Contains("sixmonths") || product.Contains("semiannual"))
        {
            return 6;
        }

        if (product.Contains("threemonths") || product.Contains("quarter"))
        {
            return 3;
        }

        return 1;
    }

    private static (int Months, int Winners) ResolveGiveawayTermAndWinners(
        PremiumOptions premium,
        PurchasePrices prices,
        string? currency,
        long amount)
    {
        if (amount <= 0 || !string.Equals(prices.Currency, currency, StringComparison.OrdinalIgnoreCase))
        {
            return (0, 0);
        }

        int[] quantities = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, .. PremiumOptions.GiveawayExtraQuantities];
        foreach (var period in premium.GetPeriods().Where(p => p.Gift).OrderByDescending(p => p.Months))
        {
            foreach (var qty in quantities)
            {
                if (prices.Price(premium.GiftPrice(period.Months, qty)) == amount)
                {
                    return (period.Months, qty);
                }
            }
        }

        return (0, 0);
    }
}
