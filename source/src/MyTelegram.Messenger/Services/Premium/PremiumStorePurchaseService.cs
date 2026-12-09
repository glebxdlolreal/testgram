using System.Text;
using MongoDB.Driver;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.Giveaways;
using MyTelegram.Messenger.Services.Payments;

namespace MyTelegram.Messenger.Services.Premium;

/// <summary>
/// Premium bought through the App Store or Google Play (<c>payments.assignAppStoreTransaction</c> /
/// <c>payments.assignPlayMarketTransaction</c>).
/// Validates purpose/pricing/gates first, then verifies the store receipt through
/// <see cref="IStoreReceiptVerifier"/> when configured; unconfigured deployments honestly refuse
/// with <c>PAYMENT_PROVIDER_INVALID</c>.
/// See https://corefork.telegram.org/api/premium
/// </summary>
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
    IGiveawayValidator? giveawayValidator = null,
    IStoreReceiptVerifier? receiptVerifier = null,
    IPremiumSubscriptionService? subscriptionService = null,
    IPremiumGiftService? giftService = null,
    IGiveawayService? giveawayService = null,
    IPremiumWelcomeNotifier? welcomeNotifier = null,
    IMongoDatabase? mongoDatabase = null) : IPremiumStorePurchaseService, ITransientDependency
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

            var prices = await purchasePricing.ForUserAsync(input.UserId);
            var months = premium.GetPeriods()
                .FirstOrDefault(p => p.Gift && prices.Price(premium.GiftPrice(p.Months, 1)) == gift.Amount &&
                                     string.Equals(prices.Currency, gift.Currency, StringComparison.OrdinalIgnoreCase))
                ?.Months ?? 0;
            if (months == 0)
            {
                RpcErrors.RpcErrors400.MonthInvalid.ThrowRpcError();
            }

            await VerifyAndClaimReceiptOrThrowAsync(input.UserId, platform, receipt, isSubscription: false);
            if (giftService == null)
            {
                RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
                return;
            }

            await giftService.DeliverAsync(input, recipientUserId, months, gift.Currency, gift.Amount, message: null, source: platform);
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

            await VerifyAndClaimReceiptOrThrowAsync(input.UserId, platform, receipt, isSubscription: false);
            if (validated.BoostChannel != null)
            {
                if (giveawayService == null)
                {
                    RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
                    return;
                }

                await giveawayService.DeliverChannelGiftCodesAsync(
                    input,
                    validated.BoostChannel.ChannelId,
                    validated.RecipientUserIds,
                    months,
                    giftCode.Currency,
                    giftCode.Amount,
                    validated.Message);
            }
            else
            {
                if (giftService == null)
                {
                    RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
                    return;
                }

                var amountPerUser = quantity == 0 ? giftCode.Amount : giftCode.Amount / quantity;
                foreach (var recipientUserId in validated.RecipientUserIds)
                {
                    await giftService.DeliverAsync(input, recipientUserId, months, giftCode.Currency, amountPerUser,
                        message: validated.Message, source: platform);
                }
            }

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

            var validated = await giveawayValidator!.ValidatePremiumGiveawayAsync(input, premiumGiveaway, winners, months);
            await VerifyAndClaimReceiptOrThrowAsync(input.UserId, platform, receipt, isSubscription: false);
            if (giveawayService == null)
            {
                RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
                return;
            }

            await giveawayService.LaunchPremiumGiveawayAsync(input, validated);
            return;
        }

        await premiumPurchaseGate.EnsureAllowedAsync(input.UserId);
        var verifiedSub = await VerifyAndClaimReceiptOrThrowAsync(input.UserId, platform, receipt, isSubscription: true);
        if (subscriptionService == null)
        {
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
            return;
        }

        var subMonths = MonthsFromStoreProduct(verifiedSub.ProductId ?? storeProduct);
        var granted = await subscriptionService.GrantAsync(input.UserId, PremiumDuration.DaysFromMonths(subMonths), platform, input.UserId);
        if (granted.BecamePremium && welcomeNotifier != null)
        {
            await welcomeNotifier.NotifyAsync(input.UserId);
        }
    }

    private async Task<StoreReceiptVerificationResult> VerifyAndClaimReceiptOrThrowAsync(
        long userId,
        string platform,
        ReadOnlyMemory<byte> receipt,
        bool isSubscription)
    {
        if (receiptVerifier == null)
        {
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
            return null!;
        }

        var result = string.Equals(platform, "appstore", StringComparison.OrdinalIgnoreCase)
            ? await receiptVerifier.VerifyAppleAsync(receipt)
            : await receiptVerifier.VerifyGooglePlayAsync(Encoding.UTF8.GetString(receipt.Span), isSubscriptionHint: isSubscription);

        if (!result.IsVerified || string.IsNullOrWhiteSpace(result.TransactionId))
        {
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
            return null!;
        }

        if (mongoDatabase != null)
        {
            var claimed = await receiptVerifier.TryClaimTransactionAsync(
                mongoDatabase, platform, result.TransactionId, userId, result.ProductId);
            if (!claimed)
            {
                RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
                return null!;
            }
        }

        return result;
    }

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
