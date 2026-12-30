using Microsoft.Extensions.Options;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Schema.Payments;
using MyTelegram.Schema;
using MyTelegram.Messenger.Services.Giveaways;
using MyTelegram.Messenger.Services.PaidMedia;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.StarsSubscriptions;
using MyTelegram.Messenger.Services.TwoFactor;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>Builds the invoice form for <see href="https://corefork.telegram.org/method/payments.getPaymentForm"/>.</summary>
internal sealed class GetPaymentFormHandler(
    IMongoDatabase mongoDatabase,
    IOptions<MyTelegramMessengerServerOptions> options,
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IUserConverterService userConverterService,
    ILogger<GetPaymentFormHandler> logger,
    IOptions<PremiumOptions> premiumOptions,
    IPremiumPurchaseGate premiumPurchaseGate,
    IPremiumCardCheckout premiumCardCheckout,
    IPremiumBotService premiumBotService,
    IStarsPurchaseGate starsPurchaseGate,
    IPurchasePricing purchasePricing,
    IStarsSubscriptionFormService starsSubscriptionFormService,
    IStarGiftPurchaseService starGiftPurchaseService,
    IStarGiftCollectibleService starGiftCollectibleService,
    IStarGiftAuctionService starGiftAuctionService,
    IPaidMediaService paidMediaService,
    ITwoFactorService twoFactorService,
    IGiveawayValidator? giveawayValidator = null)
    : RpcResultObjectHandler<RequestGetPaymentForm, IPaymentForm>
{
    protected override async Task<IPaymentForm> HandleCoreAsync(IRequestInput input, RequestGetPaymentForm obj)
    {
        var form = await BuildFormAsync(input, obj);
        if (form is TPaymentForm { NativeProvider: "stripe" } cardForm &&
            !string.IsNullOrWhiteSpace(options.Value.Stripe.SecretKey))
        {
            cardForm.CanSaveCredentials = await twoFactorService.HasPasswordAsync(input.UserId);
            cardForm.PasswordMissing = !cardForm.CanSaveCredentials;
            if (cardForm.CanSaveCredentials)
            {
                cardForm.SavedCredentials = await GetSavedCredentialsAsync(input.UserId);
            }
        }

        return form;
    }

    private async Task<IPaymentForm> BuildFormAsync(IRequestInput input, RequestGetPaymentForm obj)
    {
        logger.LogInformation("[GetPaymentForm] Invoice type: {Type}", obj.Invoice?.GetType().Name);

        if (obj.Invoice is TInputInvoiceStars starsInvoice)
        {
            logger.LogInformation("[GetPaymentForm] Stars invoice, Purpose type: {Type}", starsInvoice.Purpose?.GetType().Name);
            return await HandleStarsTopupAsync(input, starsInvoice);
        }

        if (obj.Invoice is TInputInvoiceChatInviteSubscription subscriptionInvoice)
        {
            return await HandleChatInviteSubscriptionAsync(input, subscriptionInvoice);
        }

        if (obj.Invoice is TInputInvoiceBusinessBotTransferStars transferInvoice)
        {
            var transferBotId = BusinessBotStarsTransfer.ResolveBot(input, transferInvoice);
            var transferBot = await queryProcessor.ProcessAsync(new GetUserByIdQuery(transferBotId));
            if (transferBot is not { Bot: true })
            {
                RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
            }

            return new TPaymentFormStars
            {
                FormId = await PaidMediaPaymentForms.IssueAsync(mongoDatabase, input.UserId,
                    PaidMediaPaymentForms.BusinessTransfer(transferBotId), transferInvoice.Stars),
                BotId = transferBotId,
                Title = BusinessBotStarsTransfer.Title,
                Description = string.Empty,
                Invoice = new TInvoice
                {
                    Currency = BotInvoiceHelper.StarsCurrency,
                    Prices = [new TLabeledPrice { Label = BusinessBotStarsTransfer.Title, Amount = transferInvoice.Stars }],
                },
                Users = new TVector<IUser>(userConverterService.ToUser(input, transferBot!)),
            };
        }

        if (obj.Invoice is TInputInvoiceStarGift starGiftInvoice)
        {
            var recipient = await starGiftPurchaseService.ResolveRecipientAsync(input, starGiftInvoice.Peer);
            var gift = await starGiftPurchaseService.ValidateAsync(input, starGiftInvoice, recipient);
            return await GiftFormAsync(input, obj.Invoice, gift.Title ?? "Gift", starGiftPurchaseService.PriceOf(gift, starGiftInvoice));
        }

        if (obj.Invoice is TInputInvoiceStarGiftUpgrade upgradeInvoice)
        {
            return await GiftFormAsync(input, obj.Invoice, "Upgrade",
                await starGiftCollectibleService.UpgradePriceAsync(input, upgradeInvoice.Stargift));
        }

        if (obj.Invoice is TInputInvoiceStarGiftPrepaidUpgrade prepaidForm)
        {
            return await GiftFormAsync(input, obj.Invoice, "Upgrade",
                await starGiftCollectibleService.PrepaidUpgradePriceAsync(input, prepaidForm.Peer, prepaidForm.Hash));
        }

        if (obj.Invoice is TInputInvoiceStarGiftDropOriginalDetails dropForm)
        {
            return await GiftFormAsync(input, obj.Invoice, "Remove original details",
                await starGiftCollectibleService.DropOriginalDetailsPriceAsync(input, dropForm.Stargift));
        }

        if (obj.Invoice is TInputInvoiceStarGiftTransfer transfer)
        {
            return await GiftFormAsync(input, obj.Invoice, "Transfer",
                await starGiftCollectibleService.TransferPriceAsync(input, transfer.Stargift));
        }

        if (obj.Invoice is TInputInvoiceStarGiftAuctionBid auctionBid)
        {
            return await GiftFormAsync(input, obj.Invoice, "Auction bid", await starGiftAuctionService.BidPriceAsync(input, auctionBid));
        }

        if (obj.Invoice is TInputInvoiceStarGiftResale resaleForm)
        {
            var (unique, price, ton) = await starGiftCollectibleService.ResalePriceAsync(input, resaleForm.Slug, resaleForm.Ton);
            return await GiftFormAsync(input, obj.Invoice, $"{unique.Title} #{unique.Num}", price, ton ? "TON" : "XTR");
        }

        if (obj.Invoice is TInputInvoicePremiumGiftCode giftCodeInvoice)
        {
            // Premium gift code purchase - use Stripe payment
            return await HandlePremiumGiftCodeAsync(input, giftCodeInvoice);
        }

        if (obj.Invoice is TInputInvoicePremiumGiftStars giftStarsInvoice)
        {
            return await HandlePremiumGiftStarsAsync(input, giftStarsInvoice);
        }

        // Bot invoice from message (inputInvoiceMessage)
        if (obj.Invoice is TInputInvoiceMessage invoiceMessage)
        {
            return await HandleBotInvoiceMessageAsync(input, invoiceMessage);
        }

        // Bot invoice from slug (inputInvoiceSlug)
        if (obj.Invoice is TInputInvoiceSlug invoiceSlug)
        {
            return await HandleBotInvoiceSlugAsync(input, invoiceSlug);
        }

        RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
        return default!;
    }

    /// <summary>
    /// A one-shot form for a gift invoice; <c>payments.sendStarsForm</c> must quote it with the same price.
    /// See https://corefork.telegram.org/api/gifts
    /// </summary>
    private async Task<IPaymentForm> GiftFormAsync(IRequestInput input, IInputInvoice invoice, string label, long amount, string currency = "XTR")
    {
        var formId = await StarGiftPaymentForms.IssueAsync(mongoDatabase, input.UserId, invoice, amount, currency);
        return new TPaymentFormStarGift
        {
            FormId = formId,
            Invoice = new TInvoice
            {
                Currency = currency,
                Prices = [new TLabeledPrice { Label = label, Amount = amount }],
            },
        };
    }

    /// <summary>
    /// The Stars form for gifting Premium; the price comes from the same table sendStarsForm charges.
    /// See https://corefork.telegram.org/constructor/inputInvoicePremiumGiftStars
    /// </summary>
    private async Task<IPaymentForm> HandlePremiumGiftStarsAsync(IRequestInput input, TInputInvoicePremiumGiftStars invoice)
    {
        var period = premiumOptions.Value.FindGift(invoice.Months);
        if (period == null || period.AmountStars <= 0)
        {
            RpcErrors.RpcErrors400.MonthInvalid.ThrowRpcError();
        }

        var recipientUserId = invoice.UserId switch
        {
            TInputUserSelf => input.UserId,
            TInputUser u => u.UserId,
            _ => peerHelper.GetPeer(invoice.UserId, input.UserId).PeerId
        };

        await premiumPurchaseGate.EnsureAllowedAsync(input.UserId, recipientUserId);

        return new TPaymentFormStars
        {
            FormId = await PaidMediaPaymentForms.IssueAsync(mongoDatabase, input.UserId,
                PaidMediaPaymentForms.PremiumGift(recipientUserId, invoice.Months), period!.AmountStars),
            BotId = MyTelegramConsts.NotificationServiceUserId,
            Title = "Telegram Premium Gift",
            Description = $"Gift {invoice.Months} months of Telegram Premium",
            Invoice = new TInvoice
            {
                Currency = "XTR",
                Prices = [new TLabeledPrice { Label = $"Telegram Premium ({invoice.Months} months)", Amount = period!.AmountStars }],
            },
            Users = new TVector<IUser>(),
        };
    }

    private async Task<TVector<IPaymentSavedCredentials>?> GetSavedCredentialsAsync(long userId)
    {
        var col = mongoDatabase.GetCollection<SavedPaymentCredentialDocument>("saved-payment-credentials");
        var cards = await col.Find(x => x.UserId == userId && x.CustomerId != null && x.CustomerId != "")
            .SortByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).ToListAsync();
        if (cards.Count == 0) return null;
        return new TVector<IPaymentSavedCredentials>(
            cards.Select(c => (IPaymentSavedCredentials)new TPaymentSavedCredentialsCard
            {
                Id = c.PaymentMethodId,
                Title = c.Title,
            }).ToList());
    }

    /// <summary>
    /// The card form for Premium bought with money: gift codes for specific users, a giveaway, or a
    /// subscription for oneself. Prices come from the server's period table, never from the
    /// <c>premiumGiftCodeOption</c> the client echoes back.
    /// See https://corefork.telegram.org/api/giveaways
    /// </summary>
    private async Task<IPaymentForm> HandlePremiumGiftCodeAsync(IRequestInput input, TInputInvoicePremiumGiftCode invoice)
    {
        var premium = premiumOptions.Value;
        var months = invoice.Option.Months;
        var period = invoice.Purpose is TInputStorePaymentPremiumSubscription
            ? premium.FindSubscription(months)
            : premium.FindGift(months);
        if (period == null || period.Amount <= 0)
        {
            RpcErrors.RpcErrors400.MonthInvalid.ThrowRpcError();
        }

        // Prices are in the currency of the buyer's phone number, the one the option lists quoted.
        var prices = await purchasePricing.ForUserAsync(input.UserId);
        if (!string.Equals(invoice.Option.Currency, prices.Currency, StringComparison.OrdinalIgnoreCase))
        {
            RpcErrors.RpcErrors400.CurrencyTotalAmountInvalid.ThrowRpcError();
        }

        string kind;
        List<long> recipients;
        long quantity;
        string description;
        long? boostPeerChannelId = null;
        byte[]? giftMessageBytes = null;
        switch (invoice.Purpose)
        {
            case TInputStorePaymentPremiumGiftCode giftCode:
                if (giveawayValidator != null)
                {
                    var validatedGiftCode = await giveawayValidator.ValidatePremiumGiftCodeAsync(input, giftCode);
                    recipients = validatedGiftCode.RecipientUserIds;
                    boostPeerChannelId = validatedGiftCode.BoostChannel?.ChannelId;
                    giftMessageBytes = validatedGiftCode.Message?.ToBytes();
                }
                else
                {
                    recipients = giftCode.Users
                        .Select(u => u is TInputUserSelf ? input.UserId : peerHelper.GetPeer(u, input.UserId).PeerId)
                        .Distinct()
                        .ToList();
                    if (recipients.Count == 0)
                    {
                        RpcErrors.RpcErrors400.UsersTooFew.ThrowRpcError();
                    }

                    foreach (var recipient in recipients.Where(id => id != input.UserId))
                    {
                        await PeerKindHelper.EnsureNotBotOrSystemAsync(queryProcessor, recipient);
                    }

                    giftMessageBytes = giftCode.Message?.ToBytes();
                }

                kind = PremiumCardCheckout.KindGiftCode;
                quantity = recipients.Count;
                description = boostPeerChannelId.HasValue
                    ? $"Telegram Premium Gift Codes ({recipients.Count} users, {months} months)"
                    : $"Telegram Premium Gift ({recipients.Count} users, {months} months)";
                break;

            case TInputStorePaymentPremiumGiveaway premiumGiveaway:
                quantity = invoice.Option.Users;
                if (giveawayValidator != null)
                {
                    await giveawayValidator.ValidatePremiumGiveawayAsync(input, premiumGiveaway, (int)quantity, months,
                        requireCatalogOption: true);
                }
                else if (quantity <= 0)
                {
                    RpcErrors.RpcErrors400.OptionInvalid.ThrowRpcError();
                }

                kind = PremiumCardCheckout.KindGiveaway;
                recipients = [];
                description = $"Telegram Premium Giveaway ({quantity} winners, {months} months)";
                break;

            case TInputStorePaymentPremiumSubscription:
                kind = PremiumCardCheckout.KindSubscription;
                recipients = [input.UserId];
                quantity = 1;
                description = $"Telegram Premium ({months} months)";
                break;

            default:
                RpcErrors.RpcErrors400.PurposeInvalid.ThrowRpcError();
                return null!;
        }

        await premiumPurchaseGate.EnsureAllowedAsync([input.UserId, .. recipients]);

        // A subscription is the term's own price; gifts and giveaways follow the per-quantity table.
        var amount = prices.Price(invoice.Purpose is TInputStorePaymentPremiumSubscription
            ? period!.Amount
            : premium.GiftPrice(months, (int)quantity));
        if (amount <= 0)
        {
            RpcErrors.RpcErrors400.MonthInvalid.ThrowRpcError();
        }
        var form = await premiumCardCheckout.CreateAsync(input.UserId, amount, prices.Currency, description, intent =>
        {
            intent.PremiumKind = kind;
            intent.PremiumMonths = months;
            intent.PremiumQuantity = (int)quantity;
            intent.PremiumRecipientUserIds = recipients;
            intent.PremiumBoostPeerId = boostPeerChannelId;
            intent.GiftMessageBytes = giftMessageBytes;
            intent.GiveawayPurpose = invoice.Purpose is TInputStorePaymentPremiumGiveaway ? invoice.Purpose.ToBytes() : null;
        });

        return new TPaymentForm
        {
            FormId = form.FormId,
            BotId = MyTelegramConsts.NotificationServiceUserId,
            Title = description,
            Description = description,
            NativeProvider = form.NativeProvider,
            NativeParams = new TDataJSON { Data = form.NativeParamsJson },
            ProviderId = 0,
            Url = string.Empty,
            Invoice = new TInvoice
            {
                Currency = prices.Currency,
                Prices = [new TLabeledPrice { Label = description, Amount = amount }],
            },
            Users = new TVector<IUser>(),
        };
    }

    /// <summary>
    /// Payment form for a paid invite link, i.e. a Telegram Star subscription to a channel.
    /// See https://corefork.telegram.org/api/invites#paid-invite-links
    /// </summary>
    private async Task<IPaymentForm> HandleChatInviteSubscriptionAsync(IRequestInput input, TInputInvoiceChatInviteSubscription invoice)
    {
        if (string.IsNullOrEmpty(invoice.Hash))
        {
            RpcErrors.RpcErrors400.InviteHashEmpty.ThrowRpcError();
        }

        var chatInviteReadModel = await queryProcessor.ProcessAsync(new GetChatInviteByLinkQuery(invoice.Hash));
        if (chatInviteReadModel == null || chatInviteReadModel.Revoked)
        {
            RpcErrors.RpcErrors400.InviteHashInvalid.ThrowRpcError();
        }

        if (chatInviteReadModel!.SubscriptionPricingAmount is not > 0)
        {
            RpcErrors.RpcErrors400.PricingChatInvalid.ThrowRpcError();
        }

        var channelReadModel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(chatInviteReadModel.PeerId));
        if (channelReadModel == null)
        {
            RpcErrors.RpcErrors400.ChannelIdInvalid.ThrowRpcError();
        }

        return new TPaymentFormStars
        {
            FormId = await starsSubscriptionFormService.IssueForInviteAsync(input.UserId, chatInviteReadModel.Link,
                chatInviteReadModel.SubscriptionPricingAmount!.Value, chatInviteReadModel.SubscriptionPricingPeriod ?? 0),
            BotId = input.UserId,
            Title = channelReadModel!.Title,
            Description = channelReadModel.About ?? string.Empty,
            Invoice = new TInvoice
            {
                Currency = "XTR",
                Prices = [new TLabeledPrice { Label = "Subscription", Amount = chatInviteReadModel.SubscriptionPricingAmount!.Value }],
                // Marks the form as a subscription and carries its billing period.
                SubscriptionPeriod = chatInviteReadModel.SubscriptionPricingPeriod
            },
            Users = new TVector<IUser>()
        };
    }

    /// <summary>
    /// The server's price for a Stars pack. The amount the client quotes is never charged: a pack
    /// that is not on sale is refused instead of being sold at whatever price was sent.
    /// </summary>
    private static long StarsPackPrice(long stars, PurchasePrices prices)
    {
        var offer = StarsCatalog.FindTopup(stars);
        if (offer == null)
        {
            RpcErrors.RpcErrors400.StarsAmountInvalid.ThrowRpcError();
        }

        return prices.StarsPrice(offer!.Amount);
    }

    private async Task<IPaymentForm> HandleStarsTopupAsync(IRequestInput input, TInputInvoiceStars invoice)
    {
        var stripe = options.Value.Stripe;
        long amountCents = 0;
        long stars = 0;
        long recipientUserId = 0;
        var prices = await purchasePricing.ForUserAsync(input.UserId);

        // Stars off sale for this account (or, for a gift, its recipient): see IStarsPurchaseGate.
        if (invoice.Purpose is TInputStorePaymentStarsTopup or TInputStorePaymentStarsGiveaway)
        {
            await starsPurchaseGate.EnsureAllowedAsync(input.UserId);
        }

        if (invoice.Purpose is TInputStorePaymentStarsTopup topup)
        {
            stars = topup.Stars;
            amountCents = StarsPackPrice(topup.Stars, prices);
        }
        else if (invoice.Purpose is TInputStorePaymentStarsGift gift)
        {
            stars = gift.Stars;
            amountCents = StarsPackPrice(gift.Stars, prices);
            recipientUserId = await StarsPurchaseHelper.ResolveGiftRecipientAsync(input, gift.UserId, peerHelper, queryProcessor);
            await starsPurchaseGate.EnsureAllowedAsync(input.UserId, recipientUserId);
        }
        else if (invoice.Purpose is TInputStorePaymentStarsGiveaway giveaway)
        {
            if (giveawayValidator != null)
            {
                await giveawayValidator.ValidateStarsGiveawayAsync(input, giveaway, requireCatalogOption: true);
            }

            stars = giveaway.Stars;
            // The catalogue's price for the pool, never the amount the client quotes.
            var offer = StarsCatalog.FindGiveaway(giveaway.Stars);
            if (offer == null)
            {
                RpcErrors.RpcErrors400.StarsAmountInvalid.ThrowRpcError();
            }

            amountCents = prices.StarsPrice(offer!.Amount);
        }
        else
        {
            // Premium giveaways must go through inputInvoicePremiumGiftCode, never inputInvoiceStars.
            RpcErrors.RpcErrors400.PurposeInvalid.ThrowRpcError();
        }

        string nativeParamsJson;
        long formId = Random.Shared.NextInt64();

        if (!string.IsNullOrEmpty(stripe.SecretKey))
        {
            var (clientSecret, paymentIntentId) = await StripeHelper.CreatePaymentIntentAsync(
                stripe.SecretKey, amountCents, prices.Currency, $"Telegram Stars x{stars}");

            // Store mapping formId -> paymentIntentId for later verification // Force rebuild 407-2
            await mongoDatabase.GetCollection<StripePaymentIntentDocument>("stripe-payment-intents")
                .InsertOneAsync(new StripePaymentIntentDocument
                {
                    FormId = formId,
                    PaymentIntentId = paymentIntentId,
                    ClientSecret = clientSecret,
                    UserId = input.UserId,
                    RecipientUserId = recipientUserId,
                    Stars = stars,
                    Amount = amountCents,
                    Currency = prices.Currency,
                    CreatedAt = DateTime.UtcNow,
                    GiveawayPurpose = invoice.Purpose is TInputStorePaymentStarsGiveaway
                        ? invoice.Purpose.ToBytes()
                        : null,
                });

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
            // No Stripe - store payment intent without real payment
            await mongoDatabase.GetCollection<StripePaymentIntentDocument>("stripe-payment-intents")
                .InsertOneAsync(new StripePaymentIntentDocument
                {
                    FormId = formId,
                    PaymentIntentId = $"test_{formId}",
                    ClientSecret = string.Empty,
                    UserId = input.UserId,
                    RecipientUserId = recipientUserId,
                    Stars = stars,
                    Amount = amountCents,
                    Currency = prices.Currency,
                    CreatedAt = DateTime.UtcNow,
                    GiveawayPurpose = invoice.Purpose is TInputStorePaymentStarsGiveaway
                        ? invoice.Purpose.ToBytes()
                        : null,
                });

            nativeParamsJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                publishable_key = stripe.PublishableKey,
                need_country = false,
                need_zip = false,
                need_cardholder_name = false,
            });
        }

        return new TPaymentForm
        {
            FormId = formId,
            BotId = MyTelegramConsts.NotificationServiceUserId,
            Title = $"Buy {stars} Telegram Stars",
            Description = $"Top up your Telegram Stars balance with {stars} stars",
            NativeProvider = "stripe",
            NativeParams = new TDataJSON { Data = nativeParamsJson },
            ProviderId = 0,
            Url = string.Empty,
            Invoice = new TInvoice
            {
                Currency = prices.Currency,
                Prices = [new TLabeledPrice { Label = $"{stars} Telegram Stars", Amount = amountCents }],
            },
            Users = new TVector<IUser>(),
        };
    }

    private async Task<IPaymentForm> HandleBotInvoiceMessageAsync(IRequestInput input, TInputInvoiceMessage invoiceMessage)
    {
        // Get invoice from message
        var peer = peerHelper.GetPeer(invoiceMessage.Peer, input.UserId);

        // Paid-media invoices use the message the user clicked. For forwards this
        // is the forwarded message (for example inputPeerSelf/msg_id in Saved
        // Messages), while the sellable media and revenue destination live on the
        // original channel/bot post.
        var paidMediaForm = await paidMediaService.TryBuildPaymentFormAsync(input, invoiceMessage);
        if (paidMediaForm != null)
        {
            return paidMediaForm;
        }

        // A bot invoice is resolved through the server side store, which carries the real price
        // breakdown and the invoice flags. It also knows how to cross the two message id spaces: the
        // buyer quotes the id of *their* copy, while the record is keyed by the bot's.
        var storedInvoice = await BotInvoiceHelper.ResolveMessageAsync(mongoDatabase, peerHelper, input, invoiceMessage);
        if (storedInvoice != null)
            return await BuildBotInvoiceFormAsync(input, storedInvoice);

        var messagesCol = mongoDatabase.GetCollection<MongoDB.Bson.BsonDocument>("eventflow-messagereadmodel");
        var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;
        var filter = MongoDB.Driver.Builders<MongoDB.Bson.BsonDocument>.Filter.And(
            MongoDB.Driver.Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("MessageId", invoiceMessage.MsgId),
            MongoDB.Driver.Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("OwnerPeerId", ownerPeerId)
        );
        var messageDoc = await messagesCol.Find(filter).FirstOrDefaultAsync();
        if (messageDoc == null)
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();

        // The message carries no invoice/paid-media record backing it.
        RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
        return null!;
    }

    private async Task<IPaymentForm> HandleBotInvoiceSlugAsync(IRequestInput input, TInputInvoiceSlug invoiceSlug)
    {
        var storedInvoice = await BotInvoiceHelper.FindBySlugAsync(mongoDatabase, invoiceSlug.Slug);
        if (storedInvoice == null)
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();

        return await BuildBotInvoiceFormAsync(input, storedInvoice!);
    }

    private async Task<IPaymentForm> BuildBotInvoiceFormAsync(IRequestInput input, BotInvoiceDocument storedInvoice)
    {
        if (premiumBotService.IsPremiumBotInvoice(storedInvoice))
        {
            return await premiumBotService.BuildPaymentFormAsync(input, storedInvoice);
        }

        var botUser = await queryProcessor.ProcessAsync(new GetUserByIdQuery(storedInvoice.BotId));
        if (botUser == null || !botUser.Bot)
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();

        var invoice = BotInvoiceHelper.ReadInvoice(storedInvoice);
        var botTlUser = userConverterService.ToUser(input, botUser!);

        if (!string.Equals(storedInvoice.Currency, BotInvoiceHelper.StarsCurrency, StringComparison.OrdinalIgnoreCase))
        {
            var hasProvider = !string.IsNullOrWhiteSpace(storedInvoice.Provider) ||
                              !string.IsNullOrWhiteSpace(options.Value.Stripe.SecretKey);
            if (!hasProvider || storedInvoice.TotalAmount <= 0)
            {
                RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
            }

            var form = await premiumCardCheckout.CreateAsync(
                input.UserId,
                storedInvoice.TotalAmount,
                storedInvoice.Currency,
                string.IsNullOrWhiteSpace(storedInvoice.Title) ? "Bot invoice" : storedInvoice.Title,
                intent =>
                {
                    intent.PremiumKind = PremiumCardCheckout.KindThirdPartyBotInvoice;
                    intent.BotInvoiceId = storedInvoice.Id;
                });

            return new TPaymentForm
            {
                FormId = form.FormId,
                BotId = storedInvoice.BotId,
                ProviderId = storedInvoice.BotId,
                Title = storedInvoice.Title,
                Description = storedInvoice.Description,
                Photo = BotInvoiceHelper.ReadPhoto(storedInvoice),
                NativeProvider = form.NativeProvider,
                NativeParams = new TDataJSON { Data = form.NativeParamsJson },
                Url = string.Empty,
                Invoice = invoice,
                Users = new TVector<IUser>(botTlUser),
            };
        }

        var formId = invoice.SubscriptionPeriod is { } period && !string.IsNullOrEmpty(storedInvoice.Slug)
            ? await starsSubscriptionFormService.IssueForInvoiceAsync(input.UserId, storedInvoice.Slug,
                BotInvoiceHelper.GetTotalAmount(invoice), period)
            : await PaidMediaPaymentForms.IssueAsync(mongoDatabase, input.UserId, $"invoice:{storedInvoice.Id}", storedInvoice.TotalAmount);

        return new TPaymentFormStars
        {
            FormId = formId,
            BotId = storedInvoice.BotId,
            Title = storedInvoice.Title,
            Description = storedInvoice.Description,
            Photo = BotInvoiceHelper.ReadPhoto(storedInvoice),
            Invoice = invoice,
            Users = new TVector<IUser>(botTlUser),
        };
    }
}
