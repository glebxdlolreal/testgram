using MyTelegram.Schema.Payments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using MongoDB.Bson;
using MyTelegram.Messenger.Extensions;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Giveaways;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.PaidMedia;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.StarsSubscriptions;
using MyTelegram.Messenger.Services.Premium;
using System.Net.Http.Headers;
using System.Text.Json;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

internal sealed class SendPaymentFormHandler(
    IMongoDatabase mongoDatabase,
    IOptions<MyTelegramMessengerServerOptions> options,
    IMessageAppService messageAppService,
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IObjectMessageSender objectMessageSender,
    IPrivacyAppService privacyAppService,
    IBotInvoicePaymentService botInvoicePaymentService,
    ILogger<SendPaymentFormHandler> logger,
    IPremiumPurchaseGate premiumPurchaseGate,
    IPremiumCardCheckout premiumCardCheckout,
    IPremiumGiftService premiumGiftService,
    IPremiumSubscriptionService premiumSubscriptionService,
    IPremiumBotService premiumBotService,
    IPremiumWelcomeNotifier premiumWelcomeNotifier,
    IStarsPurchaseGate starsPurchaseGate,
    IStarGiftPurchaseService starGiftPurchaseService,
    IStarGiftAuctionService starGiftAuctionService,
    IStarGiftCollectibleService starGiftCollectibleService,
    IPaidMediaService paidMediaService,
    IBoostService boostService,
    IAppConfigHelper appConfigHelper,
    IGiveawayValidator giveawayValidator,
    IGiveawayService giveawayService)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestSendPaymentForm, MyTelegram.Schema.Payments.IPaymentResult>
{
    protected override async Task<MyTelegram.Schema.Payments.IPaymentResult> HandleCoreAsync(
        IRequestInput input, MyTelegram.Schema.Payments.RequestSendPaymentForm obj)
    {
        var result = await SendFormAsync(input, obj);
        // Star gifts, auction bids, paid media and top-ups all move the payer's Stars;
        // updateStarsBalance keeps the client's wallet in sync without re-polling.
        // See https://corefork.telegram.org/api/stars#balance-and-transaction-history
        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, input.UserId);
        return result;
    }

    private async Task<MyTelegram.Schema.Payments.IPaymentResult> SendFormAsync(
        IRequestInput input, MyTelegram.Schema.Payments.RequestSendPaymentForm obj)
    {
        // Paid media invoice payment (inputInvoiceMessage)
        if (obj.Invoice is TInputInvoiceMessage paidMediaInvoice &&
            await paidMediaService.CanHandleInvoiceAsync(input, paidMediaInvoice))
        {
            return await paidMediaService.PayAsync(input, obj.FormId, paidMediaInvoice, pushBuyerStarsBalance: false);
        }

        // Bot invoice payment (inputInvoiceMessage or inputInvoiceSlug)
        if (obj.Invoice is TInputInvoiceMessage or TInputInvoiceSlug)
            return await HandleBotInvoicePaymentAsync(input, obj);

        if (StarGiftCheckout.Handles(obj.Invoice))
        {
            var checkout = new StarGiftCheckout(mongoDatabase, starGiftPurchaseService, starGiftCollectibleService, starGiftAuctionService);
            return await checkout.PayAsync(input, obj.FormId, obj.Invoice);
        }

        // Premium gift via Stars is handled by SendStarsFormHandler (payments.sendStarsForm)
        // This handler only processes Stripe payments (USD/EUR)
        // if (obj.Invoice is TInputInvoicePremiumGiftStars premiumStarsInvoice)
        //     return await HandlePremiumGiftStarsAsync(input, premiumStarsInvoice);

        // Premium gift code via Stripe
        if (obj.Invoice is TInputInvoicePremiumGiftCode premiumGiftCode)
            return await HandlePremiumGiftCodeAsync(input, premiumGiftCode, obj);

        // Nothing above matched, so this is an invoice type this server cannot settle. Report it as an
        // RPC error rather than letting an internal exception reach the client.
        if (obj.Invoice is not TInputInvoiceStars)
            RpcErrors.RpcErrors400.BotInvoiceInvalid.ThrowRpcError();

        var col = mongoDatabase.GetCollection<StripePaymentIntentDocument>("stripe-payment-intents");
        var payerUserId = input.UserId;
        // Matched on the account as well as on the form id: a form id belonging to someone else is
        // their purchase, and settling it here would credit their Stars to the caller.
        var intent = await col.Find(x => x.FormId == obj.FormId && x.UserId == payerUserId).FirstOrDefaultAsync();

        logger.LogInformation("SendPaymentForm: userId={UserId} formId={FormId} intentFound={Found} recipientUserId={RecipientUserId}",
            input.UserId, obj.FormId, intent != null, intent?.RecipientUserId ?? -1);

        if (intent == null)
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();

        // Checked again at payment time: a block switched on after the form was issued still applies.
        if (intent!.PremiumKind != null)
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
        await starsPurchaseGate.EnsureAllowedAsync(input.UserId, intent.RecipientUserId);
        if (intent.GiveawayPurpose is { Length: > 0 })
        {
            await premiumPurchaseGate.EnsureAllowedAsync(input.UserId);
            if (!appConfigHelper.GetBoolValue("giveaway_gifts_purchase_available", false))
                MyTelegram.Messenger.Services.Ai.AiTextService.FeatureDisabledError.ThrowRpcError();
        }
        else if (intent.RecipientUserId > 0 && !appConfigHelper.GetBoolValue("stars_gifts_enabled", false))
            RpcErrors.RpcErrors400.UserGiftUnavailable.ThrowRpcError();

        var tipAmount = obj.TipAmount ?? 0;
        var charge = await premiumCardCheckout.ChargeAsync(intent, obj.Credentials, tipAmount);
        if (!string.IsNullOrEmpty(charge.VerificationUrl))
        {
            return new TPaymentVerificationNeeded { Url = charge.VerificationUrl };
        }

        // Check if this is a giveaway payment
        bool isGiveaway = intent.GiveawayPurpose != null;
        logger.LogInformation("[SendPaymentForm] isGiveaway={IsGiveaway}, GiveawayPurpose length={Length}", isGiveaway, intent.GiveawayPurpose?.Length ?? 0);

        if (isGiveaway)
        {
            logger.LogInformation("[SendPaymentForm] Launching giveaway...");

            var purposeBytes = intent.GiveawayPurpose!;
            var buffer = new ReadOnlyMemory<byte>(purposeBytes);
            var purpose = buffer.Read<IInputStorePaymentPurpose>();
            logger.LogInformation("[SendPaymentForm] Purpose type: {Type}", purpose?.GetType().Name);

            if (purpose is TInputStorePaymentStarsGiveaway starsGiveaway)
            {
                logger.LogInformation("[SendPaymentForm] Launching Stars giveaway");
                var validated = await giveawayValidator.ValidateStarsGiveawayAsync(input, starsGiveaway, requireCatalogOption: true);
                await giveawayService.LaunchStarsGiveawayAsync(input, validated);
                return new TPaymentResult
                {
                    Updates = new TUpdates
                    {
                        Updates = new TVector<IUpdate>(),
                        Users = new TVector<IUser>(),
                        Chats = new TVector<IChat>(),
                        Date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                        Seq = 0
                    }
                };
            }

            RpcErrors.RpcErrors400.PurposeInvalid.ThrowRpcError();
            return null!;
        }

        var giftPurpose = (obj.Invoice as TInputInvoiceStars)?.Purpose as TInputStorePaymentStarsGift;
        var settledAmount = (intent.Currency != null ? intent.Amount : giftPurpose?.Amount ?? 0) + tipAmount;
        await StarsPurchaseHelper.CreditAsync(mongoDatabase, messageAppService, objectMessageSender, input, intent.RecipientUserId, intent.Stars,
            intent.Currency ?? giftPurpose?.Currency ?? StarsCatalog.Currency,
            settledAmount, intent.PaymentIntentId);

        return new TPaymentResult
        {
            Updates = new TUpdates { Updates = new TVector<IUpdate>(), Users = new TVector<IUser>(), Chats = new TVector<IChat>(), Date = DateTime.UtcNow.ToTimestamp(), Seq = 0 }
        };
    }

    // Removed: HandlePremiumGiftStarsAsync - now handled by SendStarsFormHandler

    /// <summary>
    /// Settles a card payment for Premium issued by getPaymentForm: gift codes for named users, a
    /// giveaway, or a subscription for oneself. What is granted is what the form quoted and stored
    /// with the intent, not what the client restates in <paramref name="invoice"/>.
    /// </summary>
    private async Task<IPaymentResult> HandlePremiumGiftCodeAsync(IRequestInput input, TInputInvoicePremiumGiftCode invoice, RequestSendPaymentForm obj)
    {
        var intent = await premiumCardCheckout.FindAsync(obj.FormId, input.UserId);
        if (intent.PremiumKind == null || intent.PremiumMonths <= 0)
        {
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
        }

        if (intent.PremiumKind is PremiumCardCheckout.KindGiveaway or PremiumCardCheckout.KindGiftCode &&
            !appConfigHelper.GetBoolValue("giveaway_gifts_purchase_available", false))
            MyTelegram.Messenger.Services.Ai.AiTextService.FeatureDisabledError.ThrowRpcError();

        var recipients = intent.PremiumRecipientUserIds ?? [];

        // Re-checked at settlement: the switch may have been thrown after the form was issued.
        await premiumPurchaseGate.EnsureAllowedAsync([input.UserId, .. recipients]);

        var charge = await premiumCardCheckout.ChargeAsync(intent, obj.Credentials, obj.TipAmount ?? 0);
        if (!string.IsNullOrEmpty(charge.VerificationUrl))
        {
            return new TPaymentVerificationNeeded { Url = charge.VerificationUrl };
        }

        var currency = intent.Currency ?? invoice.Option.Currency;
        switch (intent.PremiumKind)
        {
            case PremiumCardCheckout.KindGiftCode:
                ITextWithEntities? giftMessage = null;
                if (intent.GiftMessageBytes is { Length: > 0 } msgBytes)
                {
                    var msgBuffer = new ReadOnlyMemory<byte>(msgBytes);
                    giftMessage = msgBuffer.Read<ITextWithEntities>();
                }

                if (intent.PremiumBoostPeerId is > 0)
                {
                    await giveawayService.DeliverChannelGiftCodesAsync(
                        input,
                        intent.PremiumBoostPeerId.Value,
                        recipients,
                        intent.PremiumMonths,
                        currency,
                        intent.Amount,
                        giftMessage);
                }
                else
                {
                    var amountPerUser = recipients.Count == 0 ? intent.Amount : intent.Amount / recipients.Count;
                    foreach (var recipientUserId in recipients)
                    {
                        await premiumGiftService.DeliverAsync(input, recipientUserId, intent.PremiumMonths, currency, amountPerUser,
                            message: giftMessage, source: "gift-card");
                    }
                }

                logger.LogInformation("Premium gift purchased: from={From} users={Count} months={Months} boostPeer={BoostPeer}",
                    input.UserId, recipients.Count, intent.PremiumMonths, intent.PremiumBoostPeerId);
                break;

            case PremiumCardCheckout.KindSubscription:
                var granted = await premiumSubscriptionService.GrantAsync(input.UserId, PremiumDuration.DaysFromMonths(intent.PremiumMonths),
                    "card", input.UserId);
                if (granted.BecamePremium)
                {
                    await premiumWelcomeNotifier.NotifyAsync(input.UserId);
                }

                break;

            case PremiumCardCheckout.KindGiveaway when intent.GiveawayPurpose != null:
                var purposeBuffer = new ReadOnlyMemory<byte>(intent.GiveawayPurpose);
                var purpose = purposeBuffer.Read<IInputStorePaymentPurpose>();
                if (purpose is TInputStorePaymentPremiumGiveaway premiumGiveaway)
                {
                    var validated = await giveawayValidator.ValidatePremiumGiveawayAsync(
                        input,
                        premiumGiveaway,
                        Math.Max(1, intent.PremiumQuantity),
                        intent.PremiumMonths,
                        requireCatalogOption: true);
                    await giveawayService.LaunchPremiumGiveawayAsync(input, validated);
                    break;
                }

                RpcErrors.RpcErrors400.PurposeInvalid.ThrowRpcError();
                break;

            default:
                RpcErrors.RpcErrors400.PurposeInvalid.ThrowRpcError();
                break;
        }

        return new TPaymentResult
        {
            Updates = new TUpdates { Updates = new TVector<IUpdate>(), Users = new TVector<IUser>(), Chats = new TVector<IChat>(), Date = DateTime.UtcNow.ToTimestamp(), Seq = 0 }
        };
    }

    private async Task<IPaymentResult> HandleBotInvoicePaymentAsync(IRequestInput input, RequestSendPaymentForm obj)
    {
        // @PremiumBot's invoices are charged to a card rather than to a Stars balance.
        var storedInvoice = await BotInvoiceHelper.ResolveAsync(mongoDatabase, peerHelper, input, obj.Invoice);
        if (storedInvoice != null && premiumBotService.IsPremiumBotInvoice(storedInvoice))
        {
            return await premiumBotService.PayAsync(input, storedInvoice, obj);
        }

        if (storedInvoice != null &&
            !string.Equals(storedInvoice.Currency, BotInvoiceHelper.StarsCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return await botInvoicePaymentService.PayFiatAsync(input, storedInvoice, obj);
        }

        return await botInvoicePaymentService.PayAsync(
            input,
            obj.Invoice,
            obj.RequestedInfoId,
            obj.ShippingOptionId,
            obj.TipAmount ?? 0, obj.FormId);
    }
}
