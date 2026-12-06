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

        // Auction bid (XTR payment, no Stripe)
        if (obj.Invoice is TInputInvoiceStarGiftAuctionBid auctionBid)
            return await starGiftAuctionService.PlaceBidAsync(input, auctionBid);

        // Star Gift sending (XTR payment, no Stripe)
        if (obj.Invoice is TInputInvoiceStarGift starGiftInvoice)
            return await starGiftPurchaseService.SendAsync(input, starGiftInvoice);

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
        if (intent!.PremiumKind == null)
        {
            await starsPurchaseGate.EnsureAllowedAsync(input.UserId, intent.RecipientUserId);
        }

        var stripe = options.Value.Stripe;
        var credentialsJson = (obj.Credentials as TInputPaymentCredentials)?.Data?.Data ?? "{}";

        // Nothing below may settle until the money is known to have moved. Both of the conditions
        // guarding the Stripe call — an unconfigured server, credentials carrying no token — leave
        // that unknown, and each used to fall straight through to the credit.
        var chargeVerified = false;

        if (!string.IsNullOrEmpty(stripe.SecretKey))
        {
            string? stripeTokenId = null;
            try { var doc = JsonDocument.Parse(credentialsJson).RootElement; if (doc.TryGetProperty("id", out var idProp)) stripeTokenId = idProp.GetString(); } catch { }

            if (!string.IsNullOrEmpty(stripeTokenId))
            {
                var (existingStatus, _, _) = await StripeHelper.GetPaymentIntentAsync(stripe.SecretKey, intent!.PaymentIntentId);
                if (existingStatus != "succeeded" && existingStatus != "requires_capture")
                {
                    var paymentMethodId = await ConfirmPaymentIntentAsync(stripe.SecretKey, intent.PaymentIntentId, stripeTokenId!);
                    var (status, _, _) = await StripeHelper.GetPaymentIntentAsync(stripe.SecretKey, intent.PaymentIntentId);
                    if (status != "succeeded" && status != "requires_capture")
                        RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();

                    // Save card for future use
                    if (paymentMethodId != null)
                    {
                        var title = await StripeHelper.GetPaymentMethodTitleAsync(stripe.SecretKey, paymentMethodId);
                        if (title != null)
                        {
                            try
                            {
                                var credCol = mongoDatabase.GetCollection<SavedPaymentCredentialDocument>("saved-payment-credentials");
                                await credCol.ReplaceOneAsync(
                                    x => x.UserId == input.UserId && x.PaymentMethodId == paymentMethodId,
                                    new SavedPaymentCredentialDocument { UserId = input.UserId, PaymentMethodId = paymentMethodId, Title = title, CreatedAt = DateTime.UtcNow },
                                    new ReplaceOptions { IsUpsert = true });
                            }
                            catch (MongoWriteException ex) when (ex.WriteError?.Code == 11000)
                            {
                                // Ignore duplicate key error - card already saved
                                logger.LogWarning("Duplicate payment credential ignored: {PaymentMethodId}", paymentMethodId);
                            }
                        }
                    }
                }

                chargeVerified = true;
            }
        }

        if (!chargeVerified)
        {
            // The intent id would repeat across stands that never talked to Stripe, so the record's
            // own id is what identifies this one purchase.
            await StoreTransactionHelper.AuthorizeUnverifiedTopupAsync(
                mongoDatabase, options.Value.Payments, "stripe", intent!.Id.ToString(), payerUserId, intent.Stars);
        }

        // Check if this is a giveaway payment
        bool isGiveaway = intent!.GiveawayPurpose != null;
        logger.LogInformation("[SendPaymentForm] isGiveaway={IsGiveaway}, GiveawayPurpose length={Length}", isGiveaway, intent.GiveawayPurpose?.Length ?? 0);

        if (isGiveaway)
        {
            logger.LogInformation("[SendPaymentForm] Launching giveaway...");
            // Direct client payment → launch giveaway immediately
            // Bot/Fragment flow would use different invoice type or come from specific bot

            await col.DeleteOneAsync(x => x.Id == intent.Id);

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
        await StarsPurchaseHelper.CreditAsync(mongoDatabase, messageAppService, objectMessageSender, input, intent!.RecipientUserId, intent.Stars,
            intent.Currency ?? giftPurpose?.Currency ?? StarsCatalog.Currency,
            intent.Currency != null ? intent.Amount : giftPurpose?.Amount ?? 0, intent.PaymentIntentId);

        await col.DeleteOneAsync(x => x.Id == intent.Id);

        return new TPaymentResult
        {
            Updates = new TUpdates { Updates = new TVector<IUpdate>(), Users = new TVector<IUser>(), Chats = new TVector<IChat>(), Date = DateTime.UtcNow.ToTimestamp(), Seq = 0 }
        };
    }

    private static readonly HttpClient Http = new();

    private static async Task<string?> ConfirmPaymentIntentAsync(string secretKey, string paymentIntentId, string tokenId)
    {
        var paymentMethodId = await StripeHelper.CreatePaymentMethodAsync(secretKey, tokenId);
        var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.stripe.com/v1/payment_intents/{paymentIntentId}/confirm");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["payment_method"] = paymentMethodId });
        var response = await Http.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        var doc = JsonDocument.Parse(json).RootElement;
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Stripe confirm error: {doc.GetProperty("error").GetProperty("message").GetString()}");
        return paymentMethodId;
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

        var recipients = intent.PremiumRecipientUserIds ?? [];

        // Re-checked at settlement: the switch may have been thrown after the form was issued.
        await premiumPurchaseGate.EnsureAllowedAsync([input.UserId, .. recipients]);

        await premiumCardCheckout.ChargeAsync(intent, obj.Credentials);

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

        return await botInvoicePaymentService.PayAsync(input, obj.Invoice, obj.RequestedInfoId, obj.ShippingOptionId);
    }
}
