using MyTelegram.Schema.Payments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using MongoDB.Bson;
using MyTelegram.Messenger.Extensions;
using MyTelegram.Messenger.Services.Boosts;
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
    IAppConfigHelper appConfigHelper)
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
                // Launch Stars giveaway immediately
                return await LaunchStarsGiveawayAsync(input, starsGiveaway);
            }
            else
            {
                logger.LogInformation("[SendPaymentForm] Launching Premium giveaway");
                // Launch Premium giveaway immediately
                var premiumGiveaway = (TInputStorePaymentPremiumGiveaway)purpose;
                // A Premium giveaway is paid through inputInvoicePremiumGiftCode; one arriving with a Stars
                // top-up form carries no quote, so it gets the smallest one.
                return await LaunchPremiumGiveawayAsync(input, premiumGiveaway, winners: 1, months: 1);
            }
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

    private async Task<IPaymentResult> LaunchStarsGiveawayAsync(IRequestInput input, TInputStorePaymentStarsGiveaway giveaway)
    {
        // Validate peer
        var targetPeer = peerHelper.GetPeer(giveaway.BoostPeer, input.UserId);
        if (targetPeer.PeerType != PeerType.Channel)
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();

        // Extract giveaway data
        var winners = giveaway.Users;
        var untilDate = giveaway.UntilDate;
        var onlyNewSubscribers = giveaway.OnlyNewSubscribers;
        var winnersAreVisible = giveaway.WinnersAreVisible;
        var stars = giveaway.Stars;
        var prizeDescription = giveaway.PrizeDescription;

        var additionalChannels = new List<long>();
        if (giveaway.AdditionalPeers != null)
        {
            foreach (var peer in giveaway.AdditionalPeers)
            {
                var p = peerHelper.GetPeer(peer, input.UserId);
                if (p.PeerType == PeerType.Channel)
                    additionalChannels.Add(p.PeerId);
            }
        }

        var countries = giveaway.CountriesIso2?.ToList() ?? new List<string>();

        // Create messageMediaGiveaway
        var media = new TMessageMediaGiveaway
        {
            OnlyNewSubscribers = onlyNewSubscribers,
            WinnersAreVisible = winnersAreVisible,
            Channels = new TVector<long> { targetPeer.PeerId },
            CountriesIso2 = countries.Count > 0 ? new TVector<string>(countries) : null,
            PrizeDescription = prizeDescription,
            UntilDate = untilDate,
            Quantity = winners,
            Stars = stars
        };

        // Add additional channels if any
        if (additionalChannels.Count > 0)
        {
            media.Channels.AddRange(additionalChannels);
        }

        // Send giveaway message to channel
        var sendInput = new SendMessageInput(
            input.ToRequestInfo() with { ReqMsgId = 0 },
            input.UserId,
            targetPeer,
            string.Empty,
            Random.Shared.NextInt64(),
            sendMessageType: SendMessageType.Media,
            messageType: MessageType.Text,
            media: media
        );

        await messageAppService.SendMessageAsync([sendInput]);

        // Create giveaway document in MongoDB
        var giveawayCol = mongoDatabase.GetCollection<BsonDocument>("giveaways");
        var giveawayId = $"giveaway-{targetPeer.PeerId}-{giveaway.RandomId}";

        var startDate = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await giveawayCol.InsertOneAsync(new BsonDocument
        {
            ["_id"] = giveawayId,
            ["ChannelId"] = targetPeer.PeerId,
            ["RandomId"] = giveaway.RandomId,
            ["MsgId"] = 0, // Will be updated when message is created
            ["Type"] = "stars",
            ["Winners"] = winners,
            ["Stars"] = stars,
            ["UntilDate"] = untilDate,
            ["OnlyNewSubscribers"] = onlyNewSubscribers,
            ["WinnersAreVisible"] = winnersAreVisible,
            ["PrizeDescription"] = prizeDescription ?? "",
            ["Countries"] = new BsonArray(countries),
            ["AdditionalChannels"] = new BsonArray(additionalChannels),
            ["Status"] = "active",
            ["StartDate"] = startDate,
            ["CreatedBy"] = input.UserId
        });

        var yearlyBoosts = StarsCatalog.FindGiveaway(stars)?.YearlyBoosts ?? Math.Max(1, (int)(stars / 500));
        await boostService.RecordGiveawayBoostsAsync(
            giveawayId,
            targetPeer.PeerId,
            giveawayMsgId: 0,
            winnersCount: 1,
            multiplier: yearlyBoosts,
            expiresAt: startDate + 365 * 86400,
            stars: stars > 0 ? stars : null);

        logger.LogInformation("Stars giveaway launched: stars={Stars} winners={Winners} channel={Channel}",
            stars, winners, targetPeer.PeerId);

        // Return empty Updates (message will arrive via push)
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

    private async Task<IPaymentResult> LaunchPremiumGiveawayAsync(IRequestInput input, TInputStorePaymentPremiumGiveaway giveaway,
        int winners, int months)
    {
        await premiumPurchaseGate.EnsureAllowedAsync(input.UserId);

        logger.LogInformation("[LaunchPremiumGiveaway] START - UserId={UserId}", input.UserId);
        logger.LogInformation("[LaunchPremiumGiveaway] BoostPeer type: {Type}", giveaway.BoostPeer?.GetType().Name);

        // Validate peer
        var targetPeer = peerHelper.GetPeer(giveaway.BoostPeer, input.UserId);
        logger.LogInformation("[LaunchPremiumGiveaway] Target peer: {PeerType} {PeerId}", targetPeer.PeerType, targetPeer.PeerId);

        if (targetPeer.PeerType != PeerType.Channel)
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();

        // Winners and months are not part of TInputStorePaymentPremiumGiveaway; they come from the
        // premiumGiftCodeOption the payment form was issued for.
        var untilDate = giveaway.UntilDate;
        var onlyNewSubscribers = giveaway.OnlyNewSubscribers;
        var winnersAreVisible = giveaway.WinnersAreVisible;
        var prizeDescription = giveaway.PrizeDescription;

        var additionalChannels = new List<long>();
        if (giveaway.AdditionalPeers != null)
        {
            foreach (var peer in giveaway.AdditionalPeers)
            {
                var p = peerHelper.GetPeer(peer, input.UserId);
                if (p.PeerType == PeerType.Channel)
                    additionalChannels.Add(p.PeerId);
            }
        }

        var countries = giveaway.CountriesIso2?.ToList() ?? new List<string>();

        logger.LogInformation("[LaunchPremiumGiveaway] Creating media: winners={Winners} months={Months} untilDate={UntilDate}", winners, months, untilDate);

        // Create messageMediaGiveaway
        var media = new TMessageMediaGiveaway
        {
            OnlyNewSubscribers = onlyNewSubscribers,
            WinnersAreVisible = winnersAreVisible,
            Channels = new TVector<long> { targetPeer.PeerId },
            CountriesIso2 = countries.Count > 0 ? new TVector<string>(countries) : null,
            PrizeDescription = prizeDescription,
            UntilDate = untilDate,
            Quantity = winners,
            Months = months
        };

        // Add additional channels if any
        if (additionalChannels.Count > 0)
        {
            media.Channels.AddRange(additionalChannels);
        }

        logger.LogInformation("[LaunchPremiumGiveaway] Sending message to channel {ChannelId}", targetPeer.PeerId);

        // Generate RandomId for message
        var randomId = Random.Shared.NextInt64();

        // Send giveaway message to channel
        var sendInput = new SendMessageInput(
            input.ToRequestInfo() with { ReqMsgId = 0 },
            input.UserId,
            targetPeer,
            string.Empty,
            randomId,
            sendMessageType: SendMessageType.Media,
            messageType: MessageType.Text,
            media: media
        );

        await messageAppService.SendMessageAsync([sendInput]);

        logger.LogInformation("[LaunchPremiumGiveaway] Message sent successfully");

        // Save giveaway to MongoDB for GetGiveawayInfoHandler
        // Note: We use RandomId as temporary identifier since SendMessageAsync doesn't return MessageId
        // The actual MessageId will be assigned by event sourcing
        var giveawayCol = mongoDatabase.GetCollection<BsonDocument>("giveaways");
        var giveawayId = $"giveaway-{targetPeer.PeerId}-{randomId}";
        var startDate = DateTime.UtcNow.ToTimestamp();
        await giveawayCol.InsertOneAsync(new BsonDocument
        {
            ["_id"] = giveawayId,
            ["ChannelId"] = targetPeer.PeerId,
            ["RandomId"] = randomId,
            ["MsgId"] = 0, // Will be updated by domain event handler
            ["Type"] = "premium",
            ["Winners"] = winners,
            ["Months"] = months,
            ["UntilDate"] = untilDate,
            ["OnlyNewSubscribers"] = onlyNewSubscribers,
            ["WinnersAreVisible"] = winnersAreVisible,
            ["PrizeDescription"] = prizeDescription ?? "",
            ["Countries"] = new BsonArray(countries),
            ["AdditionalChannels"] = new BsonArray(additionalChannels),
            ["Status"] = "active",
            ["StartDate"] = startDate,
            ["CreatedBy"] = input.UserId
        });

        var perPremiumBoosts = appConfigHelper.GetInt32Value("giveaway_boosts_per_premium", 4);
        var durationSeconds = PremiumDuration.DaysFromMonths(months) * 86400;
        await boostService.RecordGiveawayBoostsAsync(
            giveawayId,
            targetPeer.PeerId,
            giveawayMsgId: 0,
            winnersCount: Math.Max(1, winners),
            multiplier: Math.Max(1, perPremiumBoosts),
            expiresAt: startDate + durationSeconds);

        logger.LogInformation("Premium giveaway launched: months={Months} winners={Winners} channel={Channel}",
            months, winners, targetPeer.PeerId);

        // Return empty Updates (message will arrive via push)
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
                var amountPerUser = recipients.Count == 0 ? intent.Amount : intent.Amount / recipients.Count;
                foreach (var recipientUserId in recipients)
                {
                    await premiumGiftService.DeliverAsync(input, recipientUserId, intent.PremiumMonths, currency, amountPerUser,
                        message: null, source: "gift-card");
                }

                logger.LogInformation("Premium gift purchased: from={From} users={Count} months={Months}",
                    input.UserId, recipients.Count, intent.PremiumMonths);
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
                    return await LaunchPremiumGiveawayAsync(input, premiumGiveaway, Math.Max(1, intent.PremiumQuantity), intent.PremiumMonths);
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
