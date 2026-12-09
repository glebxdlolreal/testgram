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
/// Informs server about a purchase made through the App Store: for official applications only.
/// Supports Premium, Stars top-ups, and Stars gifts (<c>inputStorePaymentStarsGift</c>) via either
/// server-side Stripe intent matching or configured Apple App Store Server API verification.
/// Possible errors
/// Code Type Description
/// 400 INPUT_PURPOSE_INVALID The specified payment purpose is invalid.
/// 400 PAYMENT_PROVIDER_INVALID The receipt could not be verified or store IAP is not configured.
/// 400 RECEIPT_EMPTY The specified receipt is empty.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.assignAppStoreTransaction"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class AssignAppStoreTransactionHandler(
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
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestAssignAppStoreTransaction, MyTelegram.Schema.IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(
        IRequestInput input, MyTelegram.Schema.Payments.RequestAssignAppStoreTransaction obj)
    {
        if (obj.Receipt.Length == 0)
        {
            RpcErrors.RpcErrors400.ReceiptEmpty.ThrowRpcError();
        }

        switch (obj.Purpose)
        {
            case TInputStorePaymentPremiumSubscription:
            case TInputStorePaymentGiftPremium:
            case TInputStorePaymentPremiumGiftCode:
            case TInputStorePaymentPremiumGiveaway:
                await premiumStorePurchaseService.SettleAsync(input, "appstore", obj.Receipt, obj.Purpose, storeProduct: null);
                return StoreTransactionHelper.EmptyUpdates();

            case TInputStorePaymentStarsGiveaway starsGiveaway:
                await starsPurchaseGate.EnsureAllowedAsync(input.UserId);
                var validatedGiveaway = await giveawayValidator.ValidateStarsGiveawayAsync(input, starsGiveaway, requireCatalogOption: true);
                if (storeReceiptVerifier != null && giveawayService != null)
                {
                    var verified = await VerifyAndClaimAppleAsync(input.UserId, obj.Receipt);
                    if (verified != null)
                    {
                        await giveawayService.LaunchStarsGiveawayAsync(input, validatedGiveaway);
                        return StoreTransactionHelper.EmptyUpdates();
                    }
                }

                RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
                return StoreTransactionHelper.EmptyUpdates();

            case TInputStorePaymentStarsGift starsGift:
                await SettleStarsGiftAsync(input, starsGift, obj.Receipt);
                return StoreTransactionHelper.EmptyUpdates();

            case TInputStorePaymentStarsTopup starsTopup:
                await starsPurchaseGate.EnsureAllowedAsync(input.UserId);
                await SettleStarsTopupAsync(input.UserId, starsTopup, obj.Receipt);
                return StoreTransactionHelper.EmptyUpdates();

            default:
                RpcErrors.RpcErrors400.InputPurposeInvalid.ThrowRpcError();
                return null!;
        }
    }

    private async Task SettleStarsGiftAsync(
        IRequestInput input,
        TInputStorePaymentStarsGift starsGift,
        ReadOnlyMemory<byte> receipt)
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

        // 1. Try matching pending Stripe intent embedded in receipt (legacy/self-hosted bridge).
        var stripeIntent = await TryMatchVerifiedStripeIntentAsync(input.UserId, receipt);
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

        // 2. Verify with Apple App Store Server API when configured.
        var verified = await VerifyAndClaimAppleAsync(input.UserId, receipt);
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
            title: isGift ? $"Gift {stars} Stars" : $"App Store top-up: {stars} stars",
            peerUserId: isGift ? input.UserId : null,
            peerKind: isGift ? null : StarsTransactionPeerKind.AppStore,
            transactionId: transactionId);
        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, creditUserId);
    }

    private async Task SettleStarsTopupAsync(long userId, TInputStorePaymentStarsTopup topup, ReadOnlyMemory<byte> receipt)
    {
        var stripeIntent = await TryMatchVerifiedStripeIntentAsync(userId, receipt);
        if (stripeIntent != null)
        {
            await StoreTransactionHelper.CreditStarsAsync(
                mongoDatabase, objectMessageSender, userId, stripeIntent.Stars,
                $"App Store top-up: {stripeIntent.Stars} stars", StarsTransactionPeerKind.AppStore);

            await mongoDatabase.GetCollection<StripePaymentIntentDocument>("stripe-payment-intents")
                .DeleteOneAsync(x => x.Id == stripeIntent.Id);
            return;
        }

        if (StarsCatalog.FindTopup(topup.Stars) == null)
        {
            RpcErrors.RpcErrors400.StarsAmountInvalid.ThrowRpcError();
        }

        var verified = await VerifyAndClaimAppleAsync(userId, receipt);
        if (verified == null)
        {
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
            return;
        }

        await StoreTransactionHelper.CreditStarsAsync(
            mongoDatabase, objectMessageSender, userId, topup.Stars,
            $"App Store top-up: {topup.Stars} stars", StarsTransactionPeerKind.AppStore);
    }

    private async Task<StripePaymentIntentDocument?> TryMatchVerifiedStripeIntentAsync(long userId, ReadOnlyMemory<byte> receipt)
    {
        var (paymentIntentId, formId) = ParseReceipt(receipt);
        if (string.IsNullOrEmpty(paymentIntentId) && formId == 0)
        {
            return null;
        }

        var col = mongoDatabase.GetCollection<StripePaymentIntentDocument>("stripe-payment-intents");
        var intent = !string.IsNullOrEmpty(paymentIntentId)
            ? await col.Find(x => x.PaymentIntentId == paymentIntentId && x.UserId == userId).FirstOrDefaultAsync()
            : await col.Find(x => x.FormId == formId && x.UserId == userId).FirstOrDefaultAsync();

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

    private async Task<StoreReceiptVerificationResult?> VerifyAndClaimAppleAsync(long userId, ReadOnlyMemory<byte> receipt)
    {
        if (storeReceiptVerifier == null)
        {
            return null;
        }

        var result = await storeReceiptVerifier.VerifyAppleAsync(receipt);
        if (!result.IsVerified || string.IsNullOrWhiteSpace(result.TransactionId))
        {
            return null;
        }

        var claimed = await storeReceiptVerifier.TryClaimTransactionAsync(
            mongoDatabase, "appstore", result.TransactionId, userId, result.ProductId);
        if (!claimed)
        {
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
            return null;
        }

        return result;
    }

    private static (string? PaymentIntentId, long FormId) ParseReceipt(ReadOnlyMemory<byte> receipt)
    {
        try
        {
            var root = JsonDocument.Parse(Encoding.UTF8.GetString(receipt.Span)).RootElement;
            var paymentIntentId = root.TryGetProperty("paymentIntentId", out var intentProperty)
                ? intentProperty.GetString()
                : null;
            var formId = root.TryGetProperty("formId", out var formProperty) && formProperty.TryGetInt64(out var f) ? f : 0;
            return (paymentIntentId, formId);
        }
        catch (Exception exception) when (exception is JsonException or DecoderFallbackException)
        {
            return (null, 0);
        }
    }
}
