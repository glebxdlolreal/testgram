using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Services.Premium;

/// <summary>
/// Card checkout through the configured Stripe account: creating a PaymentIntent for the payment
/// form, and settling it when the client submits card, saved-card, Apple Pay, or Google Pay
/// credentials (including 3DS <c>requires_action</c> verification and tips).
/// </summary>
public interface IPremiumCardCheckout
{
    Task<PremiumCardForm> CreateAsync(long payerUserId, long amount, string currency, string description,
        Action<StripePaymentIntentDocument> describe);

    /// <summary>The caller's still-unsettled intent behind <paramref name="formId"/>, or PAYMENT_PROVIDER_INVALID.</summary>
    Task<StripePaymentIntentDocument> FindAsync(long formId, long payerUserId);

    /// <summary>
    /// Charges the credentials and claims the intent so it can be settled exactly once.
    /// When Stripe requires 3DS / additional authentication (<c>requires_action</c>), returns
    /// <see cref="PremiumCardCharge.VerificationUrl"/> without consuming the intent so the caller
    /// can answer <c>payments.paymentVerificationNeeded</c>.
    /// </summary>
    Task<PremiumCardCharge> ChargeAsync(
        StripePaymentIntentDocument intent,
        IInputPaymentCredentials? credentials,
        long tipAmount = 0);
}

public sealed record PremiumCardForm(long FormId, string NativeProvider, string NativeParamsJson);

/// <summary>
/// Result of attempting to charge a Stripe PaymentIntent.
/// When <see cref="VerificationUrl"/> is non-null, <see cref="Verified"/> is false and the caller
/// must return <c>TPaymentVerificationNeeded</c> with that URL.
/// </summary>
public sealed record PremiumCardCharge(
    bool Verified,
    string? StripeCustomerId,
    string? StripePaymentMethodId,
    string? CredentialsTitle = null,
    string? VerificationUrl = null);

/// <inheritdoc />
public sealed class PremiumCardCheckout(
    IMongoDatabase mongoDatabase,
    IOptions<MyTelegramMessengerServerOptions> options,
    ILogger<PremiumCardCheckout> logger,
    IStripeApiClient? stripeApiClient = null) : IPremiumCardCheckout, ITransientDependency
{
    public const string CollectionName = "stripe-payment-intents";

    public const string KindGiftCode = "premium-gift-code";
    public const string KindSubscription = "premium-subscription";
    public const string KindGiveaway = "premium-giveaway";
    public const string KindBotInvoice = "premium-bot-invoice";
    public const string KindThirdPartyBotInvoice = "bot-fiat-invoice";

    private readonly IStripeApiClient _stripe = stripeApiClient ?? new StripeApiClient();

    public async Task<PremiumCardForm> CreateAsync(long payerUserId, long amount, string currency, string description,
        Action<StripePaymentIntentDocument> describe)
    {
        if (amount <= 0)
        {
            RpcErrors.RpcErrors400.InvoiceInvalid.ThrowRpcError();
        }

        var stripe = options.Value.Stripe;
        var formId = Random.Shared.NextInt64(1, long.MaxValue);
        var document = new StripePaymentIntentDocument
        {
            FormId = formId,
            UserId = payerUserId,
            CreatedAt = DateTime.UtcNow,
            Amount = amount,
            Currency = currency
        };
        describe(document);

        string nativeParamsJson;
        if (!string.IsNullOrEmpty(stripe.SecretKey))
        {
            var (clientSecret, paymentIntentId) = await _stripe.CreatePaymentIntentAsync(
                stripe.SecretKey, amount, currency, description);
            document.PaymentIntentId = paymentIntentId;
            document.ClientSecret = clientSecret;
            nativeParamsJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                publishable_key = stripe.PublishableKey,
                payment_intent_client_secret = clientSecret,
                need_country = false,
                need_zip = false,
                need_cardholder_name = false,
            });
        }
        else
        {
            document.PaymentIntentId = $"unverified_{formId}";
            nativeParamsJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                publishable_key = stripe.PublishableKey,
                need_country = false,
                need_zip = false,
                need_cardholder_name = false,
            });
        }

        await mongoDatabase.GetCollection<StripePaymentIntentDocument>(CollectionName).InsertOneAsync(document);

        return new PremiumCardForm(formId, "stripe", nativeParamsJson);
    }

    public async Task<StripePaymentIntentDocument> FindAsync(long formId, long payerUserId)
    {
        var intent = await mongoDatabase.GetCollection<StripePaymentIntentDocument>(CollectionName)
            .Find(x => x.FormId == formId && x.UserId == payerUserId)
            .FirstOrDefaultAsync();
        if (intent == null)
        {
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
        }

        return intent!;
    }

    public async Task<PremiumCardCharge> ChargeAsync(
        StripePaymentIntentDocument intent,
        IInputPaymentCredentials? credentials,
        long tipAmount = 0)
    {
        if (tipAmount < 0)
        {
            RpcErrors.RpcErrors400.CurrencyTotalAmountInvalid.ThrowRpcError();
        }

        var stripe = options.Value.Stripe;
        if (string.IsNullOrEmpty(stripe.SecretKey) ||
            intent.PaymentIntentId.StartsWith("unverified_", StringComparison.Ordinal) ||
            intent.PaymentIntentId.StartsWith("test_", StringComparison.Ordinal))
        {
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
        }

        string? customerId = null;
        string? paymentMethodId = null;
        string? savedTitle = null;
        var saveCard = false;
        string? tokenOrPmId = null;

        if (credentials is TInputPaymentCredentialsSaved savedCred)
        {
            if (string.IsNullOrWhiteSpace(savedCred.Id))
            {
                RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
            }

            var savedDoc = await mongoDatabase.GetCollection<SavedPaymentCredentialDocument>("saved-payment-credentials")
                .Find(x => x.UserId == intent.UserId && x.PaymentMethodId == savedCred.Id)
                .FirstOrDefaultAsync();
            if (savedDoc == null)
            {
                RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
            }

            paymentMethodId = savedDoc!.PaymentMethodId;
            customerId = savedDoc.CustomerId;
            savedTitle = savedDoc.Title;
        }
        else
        {
            (tokenOrPmId, saveCard) = StripeApiClient.ExtractTokenFromCredentials(credentials);
            if (string.IsNullOrEmpty(tokenOrPmId))
            {
                RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
            }
        }

        var secretKey = stripe.SecretKey!;
        var existingState = await _stripe.GetPaymentIntentAsync(secretKey, intent.PaymentIntentId);
        if (existingState == null || !IsPaid(existingState.Status))
        {
            try
            {
                if (tipAmount > 0)
                {
                    await _stripe.UpdatePaymentIntentAmountAsync(
                        secretKey,
                        intent.PaymentIntentId,
                        intent.Amount + tipAmount,
                        intent.Currency ?? "USD");
                }

                StripePaymentIntentState confirmState;
                if (paymentMethodId != null)
                {
                    confirmState = await _stripe.ConfirmPaymentIntentAsync(
                        secretKey,
                        intent.PaymentIntentId,
                        paymentMethodId,
                        customerId);
                }
                else
                {
                    if (intent.SaveCardForRenewal || saveCard)
                    {
                        customerId = await _stripe.CreateCustomerAsync(secretKey, $"Telegram user {intent.UserId}");
                        await _stripe.SaveCardForFutureUsageAsync(secretKey, intent.PaymentIntentId, customerId);
                    }

                    paymentMethodId = await _stripe.CreatePaymentMethodFromTokenAsync(secretKey, tokenOrPmId!);
                    confirmState = await _stripe.ConfirmPaymentIntentAsync(
                        secretKey,
                        intent.PaymentIntentId,
                        paymentMethodId);
                }

                if (IsRequiresAction(confirmState.Status))
                {
                    return BuildVerificationNeeded(intent, customerId, paymentMethodId, confirmState.NextActionUrl);
                }

                if (!IsPaid(confirmState.Status))
                {
                    var refreshed = await _stripe.GetPaymentIntentAsync(secretKey, intent.PaymentIntentId);
                    if (IsRequiresAction(refreshed.Status))
                    {
                        return BuildVerificationNeeded(intent, customerId, paymentMethodId, refreshed.NextActionUrl);
                    }

                    if (!IsPaid(refreshed.Status))
                    {
                        RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
                    }
                }
            }
            catch (InvalidOperationException ex)
            {
                logger.LogWarning(ex, "Card charge declined: formId={FormId} userId={UserId}", intent.FormId, intent.UserId);
                RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
            }
        }

        // Claimed once: a second submission of the same form finds nothing to delete.
        var claimed = await mongoDatabase.GetCollection<StripePaymentIntentDocument>(CollectionName)
            .DeleteOneAsync(x => x.Id == intent.Id);
        if (claimed.DeletedCount == 0)
        {
            RpcErrors.RpcErrors400.FormExpired.ThrowRpcError();
        }

        var credentialsTitle = savedTitle;
        if (credentialsTitle == null && paymentMethodId != null)
        {
            credentialsTitle = await _stripe.GetPaymentMethodTitleAsync(secretKey, paymentMethodId);
        }

        if (saveCard && paymentMethodId != null && !string.IsNullOrEmpty(credentialsTitle))
        {
            await SavePaymentCredentialAsync(intent.UserId, paymentMethodId, customerId, credentialsTitle);
        }

        logger.LogInformation("Card payment settled: formId={FormId} userId={UserId} kind={Kind} amount={Amount} tip={Tip} {Currency}",
            intent.FormId, intent.UserId, intent.PremiumKind, intent.Amount, tipAmount, intent.Currency);

        return new PremiumCardCharge(
            Verified: true,
            StripeCustomerId: customerId,
            StripePaymentMethodId: customerId != null ? paymentMethodId : null,
            CredentialsTitle: credentialsTitle,
            VerificationUrl: null);
    }

    private async Task SavePaymentCredentialAsync(long userId, string paymentMethodId, string? customerId, string title)
    {
        try
        {
            var credCol = mongoDatabase.GetCollection<SavedPaymentCredentialDocument>("saved-payment-credentials");
            await credCol.ReplaceOneAsync(
                x => x.UserId == userId && x.PaymentMethodId == paymentMethodId,
                new SavedPaymentCredentialDocument
                {
                    UserId = userId,
                    PaymentMethodId = paymentMethodId,
                    CustomerId = customerId,
                    Title = title,
                    CreatedAt = DateTime.UtcNow
                },
                new ReplaceOptions { IsUpsert = true });
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Code == 11000)
        {
            logger.LogWarning("Duplicate payment credential ignored: {PaymentMethodId}", paymentMethodId);
        }
    }

    private static PremiumCardCharge BuildVerificationNeeded(
        StripePaymentIntentDocument intent,
        string? customerId,
        string? paymentMethodId,
        string? nextActionUrl)
    {
        var url = !string.IsNullOrWhiteSpace(nextActionUrl)
            ? nextActionUrl
            : $"https://hooks.stripe.com/3d_secure_2/hosted?payment_intent={Uri.EscapeDataString(intent.PaymentIntentId)}";
        return new PremiumCardCharge(
            Verified: false,
            StripeCustomerId: customerId,
            StripePaymentMethodId: paymentMethodId,
            CredentialsTitle: null,
            VerificationUrl: url);
    }

    private static bool IsPaid(string status) => status is "succeeded" or "requires_capture";

    private static bool IsRequiresAction(string status) =>
        status is "requires_action" or "requires_source_action";
}
