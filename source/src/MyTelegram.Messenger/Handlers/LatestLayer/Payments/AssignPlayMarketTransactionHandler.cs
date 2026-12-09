using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Giveaways;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Informs server about a purchase made through the Play Store: for official applications only.
/// Supports Premium, Stars top-ups, and Stars gifts (<c>inputStorePaymentStarsGift</c>) via either
/// server-side Stripe intent matching or configured Google Play Developer API verification.
/// Possible errors
/// Code Type Description
/// 400 INPUT_PURPOSE_INVALID The specified payment purpose is invalid.
/// 400 RECEIPT_EMPTY The specified receipt is empty.
/// 400 PAYMENT_PROVIDER_INVALID The receipt could not be settled against a payment.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.assignPlayMarketTransaction"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class AssignPlayMarketTransactionHandler(
    IMongoDatabase mongoDatabase,
    IOptions<MyTelegramMessengerServerOptions> options,
    IObjectMessageSender objectMessageSender,
    IPremiumStorePurchaseService premiumStorePurchaseService,
    IStarsPurchaseGate starsPurchaseGate,
    IGiveawayValidator giveawayValidator,
    IPeerHelper? peerHelper = null,
    IQueryProcessor? queryProcessor = null,
    IMessageAppService? messageAppService = null,
    IStoreReceiptVerifier? storeReceiptVerifier = null,
    IGiveawayService? giveawayService = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestAssignPlayMarketTransaction, MyTelegram.Schema.IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(
        IRequestInput input, MyTelegram.Schema.Payments.RequestAssignPlayMarketTransaction obj)
    {
        var receiptJson = obj.Receipt?.Data;
        if (string.IsNullOrEmpty(receiptJson))
        {
            RpcErrors.RpcErrors400.ReceiptEmpty.ThrowRpcError();
        }

        var (paymentIntentId, formId, legacyPurpose) = ParseReceipt(receiptJson!);

        if (legacyPurpose == "premium" ||
            obj.Purpose is TInputStorePaymentPremiumSubscription or TInputStorePaymentGiftPremium or TInputStorePaymentPremiumGiftCode or TInputStorePaymentPremiumGiveaway)
        {
            await premiumStorePurchaseService.SettleAsync(input, "playmarket", Encoding.UTF8.GetBytes(receiptJson!),
                obj.Purpose, ReadProductId(receiptJson!));
            return StoreTransactionHelper.EmptyUpdates();
        }

        if (obj.Purpose is TInputStorePaymentStarsGiveaway starsGiveaway)
        {
            await starsPurchaseGate.EnsureAllowedAsync(input.UserId);
            var validatedGiveaway = await giveawayValidator.ValidateStarsGiveawayAsync(input, starsGiveaway, requireCatalogOption: true);
            if (storeReceiptVerifier != null && giveawayService != null)
            {
                var verified = await VerifyAndClaimGoogleAsync(input.UserId, receiptJson!, isSubscription: false);
                if (verified != null)
                {
                    await giveawayService.LaunchStarsGiveawayAsync(input, validatedGiveaway);
                    return StoreTransactionHelper.EmptyUpdates();
                }
            }

            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
            return StoreTransactionHelper.EmptyUpdates();
        }

        if (obj.Purpose is TInputStorePaymentStarsGift starsGift)
        {
            await SettleStarsGiftAsync(input, starsGift, receiptJson!, paymentIntentId, formId);
            return StoreTransactionHelper.EmptyUpdates();
        }

        // Everything past here credits Stars top-up for self.
        await starsPurchaseGate.EnsureAllowedAsync(input.UserId);

        var stripeIntent = await TryMatchVerifiedStripeIntentAsync(input.UserId, paymentIntentId, formId);
        if (stripeIntent != null)
        {
            await StoreTransactionHelper.CreditStarsAsync(
                mongoDatabase, objectMessageSender, input.UserId, stripeIntent.Stars,
                $"Stripe top-up: {stripeIntent.Stars} stars", StarsTransactionPeerKind.PlayMarket);

            await mongoDatabase.GetCollection<StripePaymentIntentDocument>("stripe-payment-intents")
                .DeleteOneAsync(x => x.Id == stripeIntent.Id);
            return StoreTransactionHelper.EmptyUpdates();
        }

        if (obj.Purpose is TInputStorePaymentStarsTopup topup)
        {
            if (StarsCatalog.FindTopup(topup.Stars) == null)
            {
                RpcErrors.RpcErrors400.StarsAmountInvalid.ThrowRpcError();
            }

            var verified = await VerifyAndClaimGoogleAsync(input.UserId, receiptJson!, isSubscription: false);
            if (verified != null)
            {
                await StoreTransactionHelper.CreditStarsAsync(
                    mongoDatabase, objectMessageSender, input.UserId, topup.Stars,
                    $"Google Play top-up: {topup.Stars} stars", StarsTransactionPeerKind.PlayMarket);
                return StoreTransactionHelper.EmptyUpdates();
            }
        }

        RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
        return StoreTransactionHelper.EmptyUpdates();
    }

    private async Task SettleStarsGiftAsync(
        IRequestInput input,
        TInputStorePaymentStarsGift starsGift,
        string receiptJson,
        string? paymentIntentId,
        long formId)
    {
        if (StarsCatalog.FindTopup(starsGift.Stars) == null)
        {
            RpcErrors.RpcErrors400.StarsAmountInvalid.ThrowRpcError();
        }

        long recipientUserId;
        if (peerHelper != null && queryProcessor != null)
        {
            recipientUserId = await StarsPurchaseHelper.ResolveGiftRecipientAsync(input, starsGift.UserId, peerHelper, queryProcessor);
        }
        else
        {
            recipientUserId = starsGift.UserId switch
            {
                TInputUserSelf => input.UserId,
                TInputUser u => u.UserId,
                _ => 0L
            };
            if (recipientUserId <= 0)
            {
                RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
            }
        }

        await starsPurchaseGate.EnsureAllowedAsync(input.UserId, recipientUserId);

        var stripeIntent = await TryMatchVerifiedStripeIntentAsync(input.UserId, paymentIntentId, formId);
        if (stripeIntent != null)
        {
            var effectiveRecipient = stripeIntent.RecipientUserId > 0 ? stripeIntent.RecipientUserId : recipientUserId;
            await CreditGiftOrTopupAsync(input, effectiveRecipient, stripeIntent.Stars,
                stripeIntent.Currency ?? starsGift.Currency ?? StarsCatalog.Currency,
                stripeIntent.Amount > 0 ? stripeIntent.Amount : starsGift.Amount,
                stripeIntent.PaymentIntentId);
            await mongoDatabase.GetCollection<StripePaymentIntentDocument>("stripe-payment-intents")
                .DeleteOneAsync(x => x.Id == stripeIntent.Id);
            return;
        }

        var verified = await VerifyAndClaimGoogleAsync(input.UserId, receiptJson, isSubscription: false);
        if (verified == null)
        {
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
            return;
        }

        await CreditGiftOrTopupAsync(input, recipientUserId, starsGift.Stars,
            string.IsNullOrWhiteSpace(starsGift.Currency) ? StarsCatalog.Currency : starsGift.Currency,
            starsGift.Amount,
            verified.TransactionId!);
    }

    private async Task CreditGiftOrTopupAsync(
        IRequestInput input,
        long recipientUserId,
        long stars,
        string currency,
        long amount,
        string transactionId)
    {
        if (messageAppService != null && recipientUserId > 0 && recipientUserId != input.UserId)
        {
            await StarsPurchaseHelper.CreditAsync(
                mongoDatabase, messageAppService, objectMessageSender, input,
                recipientUserId, stars, currency, amount, transactionId);
            return;
        }

        var creditUserId = recipientUserId > 0 ? recipientUserId : input.UserId;
        var isGift = recipientUserId > 0 && recipientUserId != input.UserId;
        await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, creditUserId, stars);
        await StarsBalanceHelper.AddTransactionAsync(
            mongoDatabase,
            creditUserId,
            stars,
            gift: isGift,
            title: isGift ? $"Gift {stars} Stars" : $"Google Play top-up: {stars} stars",
            peerUserId: isGift ? input.UserId : null,
            peerKind: isGift ? null : StarsTransactionPeerKind.PlayMarket,
            transactionId: transactionId);
        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, creditUserId);
    }

    private async Task<StripePaymentIntentDocument?> TryMatchVerifiedStripeIntentAsync(
        long userId,
        string? paymentIntentId,
        long formId)
    {
        if (string.IsNullOrEmpty(paymentIntentId) && formId == 0)
        {
            return null;
        }

        var collection = mongoDatabase.GetCollection<StripePaymentIntentDocument>("stripe-payment-intents");
        var intent = !string.IsNullOrEmpty(paymentIntentId)
            ? await collection.Find(x => x.PaymentIntentId == paymentIntentId && x.UserId == userId).FirstOrDefaultAsync()
            : await collection.Find(x => x.FormId == formId && x.UserId == userId).FirstOrDefaultAsync();

        if (intent == null)
        {
            return null;
        }

        var stripe = options.Value.Stripe;
        if (string.IsNullOrEmpty(stripe.SecretKey))
        {
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
            return null;
        }

        var (status, _, _) = await StripeHelper.GetPaymentIntentAsync(stripe.SecretKey, intent.PaymentIntentId);
        if (status != "succeeded")
        {
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
            return null;
        }

        return intent;
    }

    private async Task<StoreReceiptVerificationResult?> VerifyAndClaimGoogleAsync(
        long userId,
        string receiptJson,
        bool isSubscription)
    {
        if (storeReceiptVerifier == null)
        {
            return null;
        }

        var result = await storeReceiptVerifier.VerifyGooglePlayAsync(receiptJson, isSubscriptionHint: isSubscription);
        if (!result.IsVerified || string.IsNullOrWhiteSpace(result.TransactionId))
        {
            return null;
        }

        var claimed = await storeReceiptVerifier.TryClaimTransactionAsync(
            mongoDatabase, "playmarket", result.TransactionId, userId, result.ProductId);
        if (!claimed)
        {
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
            return null;
        }

        return result;
    }

    private static string? ReadProductId(string receiptJson)
    {
        try
        {
            var root = JsonDocument.Parse(receiptJson).RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("productId", out var product)
                ? product.GetString()
                : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static (string? PaymentIntentId, long FormId, string? Purpose) ParseReceipt(string receiptJson)
    {
        try
        {
            var root = JsonDocument.Parse(receiptJson).RootElement;
            var paymentIntentId = root.TryGetProperty("paymentIntentId", out var intentProperty)
                ? intentProperty.GetString()
                : null;
            var formId = root.TryGetProperty("formId", out var formProperty) && formProperty.TryGetInt64(out var f) ? f : 0;
            var purpose = root.TryGetProperty("purpose", out var purposeProperty)
                ? purposeProperty.GetString()
                : null;
            return (paymentIntentId, formId, purpose);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return (null, 0, null);
        }
    }
}
