using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.PaidMedia;
using MyTelegram.Messenger.Services.StarsSubscriptions;

namespace MyTelegram.Messenger.Services.Payments;

public enum BotRenewalResult { Renewed, AlreadyClaimed, InsufficientBalance, MissingInvoice }

/// <summary>
/// Settles a bot invoice: pre-checkout, the Stars transfer with its affiliate split, the service
/// message both parties see, and the receipt behind it.
/// </summary>
/// <remarks>
/// Shared by <c>payments.sendPaymentForm</c> and <c>payments.sendStarsForm</c>. Which of the two a
/// client calls is not a choice the server makes: tdlib's <c>send_payment_form</c> sends
/// <c>sendStarsForm</c> whenever no card credentials are involved, which for a Telegram Stars invoice
/// is always, and <c>sendPaymentForm</c> otherwise. Both therefore have to end up here.
/// See https://corefork.telegram.org/api/payments
/// </remarks>
public interface IBotInvoicePaymentService
{
    /// <summary>True when this invoice is a bot invoice backed by a server side record.</summary>
    Task<bool> CanHandleAsync(IRequestInput input, IInputInvoice invoice);

    Task<Schema.Payments.IPaymentResult> PayAsync(
        IRequestInput input,
        IInputInvoice invoice,
        string? requestedInfoId,
        string? shippingOptionId,
        long tipAmount = 0, long formId = 0);

    /// <summary>
    /// Settles a third-party bot fiat invoice via Stripe card checkout (including pre-checkout query,
    /// tip validation, 3DS <c>TPaymentVerificationNeeded</c>, service message and payment receipt).
    /// </summary>
    Task<Schema.Payments.IPaymentResult> PayFiatAsync(
        IRequestInput input,
        BotInvoiceDocument storedInvoice,
        Schema.Payments.RequestSendPaymentForm request);

    /// <summary>
    /// Records an invoice that was settled outside the Stars ledger (a card charge for a built-in bot's
    /// invoice): the <c>messageActionPaymentSent</c> receipt, <c>receipt_msg_id</c> on the invoice
    /// message and the stored receipt <c>payments.getPaymentReceipt</c> reads.
    /// </summary>
    /// <param name="credentialsTitle">How the card shows on the receipt ("Visa •••• 4242"), when known.</param>
    Task CompleteExternalChargeAsync(IRequestInput input, BotInvoiceDocument storedInvoice, string chargeId,
        string? credentialsTitle = null);

    /// <summary>
    /// Charges the next period of a bot subscription: debits the subscriber, credits the bot, writes
    /// both ledger rows and tells the bot with a <c>messageActionPaymentSentMe</c> carrying
    /// <c>recurring_used</c> and the new <c>subscription_until_date</c>. Only an actual failed
    /// debit should trigger a payment_failed notification.
    /// See https://corefork.telegram.org/api/subscriptions#bot-subscriptions
    /// </summary>
    Task<BotRenewalResult> RenewSubscriptionAsync(StarsSubscriptionDocument subscription);
}

public class BotInvoicePaymentService(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IObjectMessageSender objectMessageSender,
    IMessageAppService messageAppService,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IStarsSubscriptionService starsSubscriptionService,
    ILogger<BotInvoicePaymentService> logger,
    Services.Premium.IPremiumCardCheckout? cardCheckout = null,
    IStarsSubscriptionFormService? forms = null) : IBotInvoicePaymentService, ITransientDependency
{
    /// <summary>"Telegram must receive an answer within 10 seconds after the pre-checkout query was sent."</summary>
    private static readonly TimeSpan PrecheckoutTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PrecheckoutPollInterval = TimeSpan.FromMilliseconds(500);

    public Task CompleteExternalChargeAsync(IRequestInput input, BotInvoiceDocument storedInvoice, string chargeId,
        string? credentialsTitle = null)
    {
        return CompleteAsync(input, storedInvoice, BotInvoiceHelper.ReadInvoice(storedInvoice), chargeId,
            requestedInfo: null, shippingOptionId: null, credentialsTitle);
    }

    public async Task<bool> CanHandleAsync(IRequestInput input, IInputInvoice invoice)
    {
        return await BotInvoiceHelper.ResolveAsync(mongoDatabase, peerHelper, input, invoice) != null;
    }

    public async Task<Schema.Payments.IPaymentResult> PayAsync(
        IRequestInput input,
        IInputInvoice invoice,
        string? requestedInfoId,
        string? shippingOptionId,
        long tipAmount = 0, long formId = 0)
    {
        // The invoice the bot actually created — payload, provider and every invoice flag — lives in
        // the server side store; messageMediaInvoice only ever carried the display fields.
        var storedInvoice = await BotInvoiceHelper.ResolveAsync(mongoDatabase, peerHelper, input, invoice);
        if (storedInvoice == null)
        {
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
        }

        var botId = storedInvoice!.BotId;
        var title = storedInvoice.Title;
        var payload = storedInvoice.Payload;
        var invoiceDetails = BotInvoiceHelper.ReadInvoice(storedInvoice);
        var totalAmount = ValidateAndApplyTip(storedInvoice.TotalAmount, invoiceDetails, tipAmount);

        var botUser = await queryProcessor.ProcessAsync(new GetUserByIdQuery(botId));
        if (botUser == null || !botUser.Bot)
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        }

        if (storedInvoice.Currency != BotInvoiceHelper.StarsCurrency)
        {
            RpcErrors.RpcErrors400.CurrencyTotalAmountInvalid.ThrowRpcError();
        }

        // The order information the user validated earlier travels with the pre-checkout query and
        // ends up on the service message the bot receives.
        var requestedInfo = await ReadValidatedInfoAsync(input.UserId, requestedInfoId);
        if (invoiceDetails.ShippingAddressRequested && requestedInfo?.ShippingAddress == null)
        {
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
        }

        var balance = await StarsBalanceHelper.GetBalanceAsync(mongoDatabase, input.UserId);
        if (balance < totalAmount)
        {
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
        }

        var (commissionAmount, commissionPermille, affiliatePeerId, affiliatePeerType) =
            await ResolveAffiliateAsync(input.UserId, botId, totalAmount);

        var threaded = (await BotForumSettings.GetAsync(mongoDatabase, botId)).View;
        var (botAmount, nanos) = NetSale(totalAmount, commissionAmount, threaded);
        if (formId == 0) RpcErrors.RpcErrors400.FormIdEmpty.ThrowRpcError();
        var formKey = $"invoice:{input.UserId}:{botId}:{formId}";
        var subscription = invoiceDetails.SubscriptionPeriod.HasValue && !string.IsNullOrEmpty(storedInvoice.Slug);
        if (subscription)
        {
            await (forms ?? new StarsSubscriptionFormService(mongoDatabase)).ValidateForInvoiceAsync(formId,
                input.UserId, storedInvoice.Slug!, storedInvoice.TotalAmount);
            if (!await ClaimAsync(formKey)) RpcErrors.RpcErrors400.FormSubmitDuplicate.ThrowRpcError();
        }
        else await PaidMediaPaymentForms.ConsumeAsync(mongoDatabase, input.UserId, formId, $"invoice:{storedInvoice.Id}", storedInvoice.TotalAmount);

        Task ReleaseAsync() => subscription ? ReleaseClaimAsync(formKey) : PaidMediaPaymentForms.ReleaseAsync(mongoDatabase, formId);
        try
        {
            var (success, error) = await SendPrecheckoutQueryAndWaitAsync(
                botId, input.UserId, payload, storedInvoice.Currency, totalAmount, requestedInfo, shippingOptionId);
            if (!success) throw new RpcException(new RpcError(400, error ?? "PRECHECKOUT_FAILED"));
        }
        catch
        {
            await ReleaseAsync();
            throw;
        }

        // Debit atomically: TryDebitAsync only succeeds when the balance already covers the amount, so
        // two concurrent checkouts cannot both pass the earlier read-then-write check and mint stars.
        if (!await StarsBalanceHelper.TryDebitAsync(mongoDatabase, input.UserId, totalAmount))
        {
            await ReleaseAsync();
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
        }

        await StarsBalanceHelper.CreditSaleAsync(mongoDatabase, botId, botAmount, nanos);

        // One charge, one transaction id on both sides: it is the telegram_payment_charge_id the bot
        // quotes back to payments.refundStarsCharge, and the id the buyer sees in the history.
        // See https://corefork.telegram.org/api/payments#6-refunds
        var chargeId = StarsBalanceHelper.NewTransactionId();
        var photo = BotInvoiceHelper.ReadPhoto(storedInvoice);
        var description = string.IsNullOrEmpty(storedInvoice.Description) ? null : storedInvoice.Description;
        var subscriptionPeriod = invoiceDetails.SubscriptionPeriod is > 0 and var period ? period : (int?)null;
        var subscriptionId = subscriptionPeriod.HasValue ? StarsSubscriptionService.BuildBotId(input.UserId, botId, chargeId) : null;

        await StarsBalanceHelper.AddTransactionAsync(
            mongoDatabase, input.UserId, -totalAmount, title: title, description: description, photo: photo,
            peerUserId: botId, transactionId: chargeId,
            subscriptionId: subscriptionId, subscriptionPeriod: subscriptionPeriod);

        // bot_payload is only ever shown to the bot itself.
        await StarsBalanceHelper.AddTransactionAsync(
            mongoDatabase,
            botId,
            botAmount,
            nanos: nanos, grossStars: threaded ? totalAmount : null,
            title: title,
            description: description,
            photo: photo,
            peerUserId: input.UserId,
            transactionId: chargeId,
            botPayload: payload,
            subscriptionId: subscriptionId,
            subscriptionPeriod: subscriptionPeriod,
            starrefCommissionPermille: commissionAmount > 0 ? commissionPermille : null,
            starrefPeerUserId: commissionAmount > 0 && affiliatePeerType == PeerType.User ? affiliatePeerId : null,
            starrefPeerChannelId: commissionAmount > 0 && affiliatePeerType == PeerType.Channel ? affiliatePeerId : null,
            starrefAmount: commissionAmount > 0 ? commissionAmount : null);

        if (commissionAmount > 0 && affiliatePeerId > 0)
        {
            if (affiliatePeerType == PeerType.Channel)
            {
                // A channel's Stars are its revenue ledger, not a user wallet keyed by the channel id.
                await ChannelRevenueHelper.CreditAsync(mongoDatabase, affiliatePeerId, ChannelRevenueHelper.StarsCurrency,
                    commissionAmount, sourceUserId: botId, title: $"Commission from {title}");
                var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(affiliatePeerId));
                if (channel != null)
                {
                    await BalancePushHelper.PushChannelRevenueStatusAsync(objectMessageSender, mongoDatabase,
                        channel, ChannelRevenueHelper.StarsCurrency);
                }
            }
            else
            {
                await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, affiliatePeerId, commissionAmount);
                await StarsBalanceHelper.AddTransactionAsync(
                    mongoDatabase, affiliatePeerId, commissionAmount,
                    title: $"Commission from {title}", peerUserId: botId);
                await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, affiliatePeerId);
            }

            await StarRefAffiliateHelper.IncrementConnectionRevenueAsync(
                mongoDatabase, botId, affiliatePeerId, affiliatePeerType, commissionAmount);

            logger.LogInformation("Affiliate commission transferred: affiliate={Affiliate} amount={Amount}",
                affiliatePeerId, commissionAmount);
        }

        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, botId);
        await BalancePushHelper.PushBotRevenueStatusAsync(objectMessageSender, mongoDatabase, botId, ChannelRevenueHelper.StarsCurrency);

        logger.LogInformation("Bot invoice paid: userId={UserId} botId={BotId} amount={Amount} commission={Commission}",
            input.UserId, botId, totalAmount, commissionAmount);

        await CompleteAsync(input, storedInvoice, invoiceDetails, chargeId, requestedInfo, shippingOptionId, totalAmountOverride: totalAmount);

        return new Schema.Payments.TPaymentResult
        {
            Updates = new TUpdates
            {
                Updates = new TVector<IUpdate>(),
                Users = new TVector<IUser>(),
                Chats = new TVector<IChat>(),
                Date = DateTime.UtcNow.ToTimestamp(),
                Seq = 0
            }
        };
    }

    public async Task<Schema.Payments.IPaymentResult> PayFiatAsync(
        IRequestInput input,
        BotInvoiceDocument storedInvoice,
        Schema.Payments.RequestSendPaymentForm request)
    {
        if (cardCheckout == null)
        {
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
        }

        var botUser = await queryProcessor.ProcessAsync(new GetUserByIdQuery(storedInvoice.BotId));
        if (botUser == null || !botUser.Bot)
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        }

        var invoiceDetails = BotInvoiceHelper.ReadInvoice(storedInvoice);
        var tipAmount = request.TipAmount ?? 0;
        var totalAmount = ValidateAndApplyTip(storedInvoice.TotalAmount, invoiceDetails, tipAmount);

        var requestedInfo = await ReadValidatedInfoAsync(input.UserId, request.RequestedInfoId);
        if (invoiceDetails.ShippingAddressRequested && requestedInfo?.ShippingAddress == null)
        {
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
        }

        var intent = await cardCheckout!.FindAsync(request.FormId, input.UserId);
        if (intent.PremiumKind != Services.Premium.PremiumCardCheckout.KindThirdPartyBotInvoice ||
            (intent.BotInvoiceId != null &&
             intent.BotInvoiceId != storedInvoice.Id &&
             intent.BotInvoiceId != BotInvoiceHelper.MakeSlugId(storedInvoice.Slug)))
        {
            RpcErrors.RpcErrors400.PaymentProviderInvalid.ThrowRpcError();
        }

        var (precheckoutSuccess, precheckoutError) = await SendPrecheckoutQueryAndWaitAsync(
            storedInvoice.BotId,
            input.UserId,
            storedInvoice.Payload,
            storedInvoice.Currency,
            totalAmount,
            requestedInfo,
            request.ShippingOptionId);

        if (!precheckoutSuccess)
        {
            throw new RpcException(new RpcError(400, precheckoutError ?? "PRECHECKOUT_FAILED"));
        }

        var charge = await cardCheckout.ChargeAsync(intent, request.Credentials, tipAmount);
        if (!string.IsNullOrEmpty(charge.VerificationUrl))
        {
            return new Schema.Payments.TPaymentVerificationNeeded { Url = charge.VerificationUrl };
        }

        await CompleteAsync(
            input,
            storedInvoice,
            invoiceDetails,
            intent.PaymentIntentId,
            requestedInfo,
            request.ShippingOptionId,
            charge.CredentialsTitle,
            totalAmountOverride: totalAmount);

        return new Schema.Payments.TPaymentResult
        {
            Updates = new TUpdates
            {
                Updates = new TVector<IUpdate>(),
                Users = new TVector<IUser>(),
                Chats = new TVector<IChat>(),
                Date = DateTime.UtcNow.ToTimestamp(),
                Seq = 0
            }
        };
    }

    private static long ValidateAndApplyTip(long baseAmount, IInvoice invoiceDetails, long tipAmount)
    {
        if (tipAmount < 0)
        {
            RpcErrors.RpcErrors400.CurrencyTotalAmountInvalid.ThrowRpcError();
        }

        if (tipAmount > 0)
        {
            if (invoiceDetails.MaxTipAmount is not > 0 || tipAmount > invoiceDetails.MaxTipAmount.Value)
            {
                RpcErrors.RpcErrors400.CurrencyTotalAmountInvalid.ThrowRpcError();
            }
        }

        return baseAmount + tipAmount;
    }

    /// <summary>
    /// The buyer's own copy of the invoice message, or null when there is none to point at.
    /// </summary>
    /// <remarks>
    /// The stored record is keyed by the bot's copy; the two copies of a private chat message are
    /// linked by <c>BatchId</c>. Both the service message's <c>reply_to</c> and
    /// <c>receipt_msg_id</c> address messages inside the buyer's chat with the bot, so an invoice that
    /// was posted to a channel — or exported as a bare link, with no message at all — has nothing to
    /// link to and is skipped.
    /// </remarks>
    private async Task<IMessageReadModel?> ResolveBuyerInvoiceMessageAsync(long buyerUserId, BotInvoiceDocument storedInvoice)
    {
        if (storedInvoice.MsgId == 0)
        {
            return null;
        }

        var botCopy = await queryProcessor.ProcessAsync(new GetMessageByIdQuery(
            MessageId.Create(storedInvoice.OwnerPeerId, storedInvoice.MsgId).Value));

        if (botCopy == null || botCopy.ToPeerType != PeerType.User)
        {
            return null;
        }

        if (botCopy.OwnerPeerId == buyerUserId)
        {
            return botCopy;
        }

        if (botCopy.BatchId == Guid.Empty)
        {
            return null;
        }

        var buyerCopy = await queryProcessor.ProcessAsync(
            new GetMessageByBatchIdQuery(botCopy.BatchId, botCopy.OwnerPeerId));

        return buyerCopy?.OwnerPeerId == buyerUserId ? buyerCopy : null;
    }

    private Task<(long Amount, int Permille, long PeerId, PeerType PeerType)> ResolveAffiliateAsync(
        long userId,
        long botId,
        long totalAmount)
    {
        return StarRefAffiliateHelper.ResolveAffiliateAsync(mongoDatabase, userId, botId, totalAmount);
    }

    /// <summary>
    /// Reads back the order information the client validated with payments.validateRequestedInfo.
    /// </summary>
    /// <remarks>
    /// The record is scoped to the caller, so quoting somebody else's <c>requested_info_id</c> yields
    /// nothing rather than another user's address.
    /// </remarks>
    private async Task<IPaymentRequestedInfo?> ReadValidatedInfoAsync(long userId, string? requestedInfoId)
    {
        if (string.IsNullOrEmpty(requestedInfoId))
        {
            return null;
        }

        var validation = await mongoDatabase.GetCollection<BsonDocument>("payment-requested-info-validations")
            .Find(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("_id", requestedInfoId),
                Builders<BsonDocument>.Filter.Eq("user_id", userId)))
            .FirstOrDefaultAsync();

        if (validation == null ||
            !validation.TryGetValue("info", out var infoValue) ||
            !infoValue.IsBsonBinaryData)
        {
            return null;
        }

        var buffer = new ReadOnlyMemory<byte>(infoValue.AsBsonBinaryData.Bytes);
        return buffer.Read<IPaymentRequestedInfo>();
    }

    /// <summary>
    /// Asks the bot to confirm the order and waits for messages.setBotPrecheckoutResults.
    /// </summary>
    private async Task<(bool Success, string? Error)> SendPrecheckoutQueryAndWaitAsync(
        long botId,
        long userId,
        byte[] payload,
        string currency,
        long totalAmount,
        IPaymentRequestedInfo? requestedInfo,
        string? shippingOptionId)
    {
        var queryId = Random.Shared.NextInt64();
        var collection = mongoDatabase.GetCollection<BsonDocument>("pending_precheckout_queries");
        var queryFilter = Builders<BsonDocument>.Filter.Eq("query_id", queryId);

        await collection.InsertOneAsync(new BsonDocument
        {
            ["_id"] = $"precheckout-{queryId}",
            ["query_id"] = queryId,
            ["bot_id"] = botId,
            ["user_id"] = userId,
            ["payload"] = payload,
            ["currency"] = currency,
            ["total_amount"] = totalAmount,
            ["created_at"] = DateTime.UtcNow.ToTimestamp(),
            ["success"] = false,
            ["error"] = "",
            ["responded_at"] = 0
        });

        var update = new TUpdateBotPrecheckoutQuery
        {
            QueryId = queryId,
            UserId = userId,
            Payload = payload,
            Currency = currency,
            TotalAmount = totalAmount,
            Info = requestedInfo,
            ShippingOptionId = shippingOptionId
        };

        try
        {
            await objectMessageSender.PushMessageToPeerAsync(
                new Peer(PeerType.User, botId),
                new TUpdates
                {
                    Updates = new TVector<IUpdate> { update },
                    Users = new TVector<IUser>(),
                    Chats = new TVector<IChat>(),
                    Date = DateTime.UtcNow.ToTimestamp(),
                    Seq = 0
                });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send precheckout query to bot: queryId={QueryId} botId={BotId}", queryId, botId);
            await collection.DeleteOneAsync(queryFilter);
            return (false, "BOT_PRECHECKOUT_TIMEOUT");
        }

        var deadline = DateTime.UtcNow + PrecheckoutTimeout;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(PrecheckoutPollInterval);

            var query = await collection.Find(queryFilter).FirstOrDefaultAsync();
            if (query == null || query["responded_at"].AsInt32 <= 0)
            {
                continue;
            }

            var success = query["success"].AsBoolean;
            var error = query.Contains("error") && !query["error"].IsBsonNull ? query["error"].AsString : null;

            await collection.DeleteOneAsync(queryFilter);

            logger.LogInformation("Bot precheckout response received: queryId={QueryId} success={Success}", queryId, success);

            return (success, error);
        }

        await collection.DeleteOneAsync(queryFilter);
        logger.LogWarning("Bot precheckout timeout: queryId={QueryId} botId={BotId}", queryId, botId);

        return (false, "BOT_PRECHECKOUT_TIMEOUT");
    }

    /// <summary>
    /// Emits the service message the checkout is required to generate and stores the receipt behind it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One message is created, in the buyer's chat with the bot. It is stored as
    /// <c>messageActionPaymentSentMe</c> — payload and charge included — and
    /// <c>MessageServiceMapper</c> downgrades it to <c>messageActionPaymentSent</c> for everyone who is
    /// not the bot, the same way it already handles Passport's <c>secureValuesSentMe</c>.
    /// </para>
    /// <para>
    /// The message <em>replies to the invoice</em>, as the API requires: tdlib builds
    /// <c>messagePaymentSuccessful.invoice_chat_id</c> / <c>invoice_message_id</c> out of the service
    /// message's <c>reply_to</c> (<c>MessageContent.cpp</c>, <c>messageActionPaymentSent</c> branch),
    /// so without it the client cannot jump from the receipt back to what was bought.
    /// </para>
    /// <para>
    /// Clients open the receipt from this very message (tdlib's <c>get_payment_receipt</c> passes the
    /// payment-successful message id straight to <c>payments.getPaymentReceipt</c>), so the receipt is
    /// keyed by it. The invoice message additionally gets <c>receipt_msg_id</c> pointing back here,
    /// which is what turns its <em>Pay</em> button into <em>Receipt</em>.
    /// </para>
    /// <para>See https://corefork.telegram.org/api/payments#5-checkout </para>
    /// </remarks>
    private async Task CompleteAsync(
        IRequestInput input,
        BotInvoiceDocument storedInvoice,
        IInvoice invoiceDetails,
        string chargeId,
        IPaymentRequestedInfo? requestedInfo,
        string? shippingOptionId,
        string? credentialsTitle = null,
        long? totalAmountOverride = null)
    {
        var effectiveTotalAmount = totalAmountOverride ?? storedInvoice.TotalAmount;
        // The buyer is the sender of the service message, so its id comes from the buyer's id space —
        // the same one payments.getPaymentReceipt will quote back.
        var receiptMessageId = (int)await idGenerator.NextIdAsync(IdType.MessageId, input.UserId);
        var buyerInvoiceMessage = await ResolveBuyerInvoiceMessageAsync(input.UserId, storedInvoice);

        // A subscription invoice starts a bot subscription the bot can later end with
        // payments.botCancelStarsSubscription, quoting this charge. Every payment starts one of its own:
        // "any number of subscriptions can be active for a given bot at the same time".
        // See https://corefork.telegram.org/api/subscriptions#bot-subscriptions
        int? subscriptionUntilDate = null;
        if (invoiceDetails.SubscriptionPeriod is > 0 and var period)
        {
            var subscription = await starsSubscriptionService.RecordBotSubscriptionAsync(
                input.UserId,
                storedInvoice.BotId,
                chargeId,
                period,
                effectiveTotalAmount,
                storedInvoice.Title,
                storedInvoice.Photo,
                storedInvoice.Slug,
                storedInvoice.Payload);
            subscriptionUntilDate = subscription.UntilDate;
        }

        var action = new TMessageActionPaymentSentMe
        {
            Currency = storedInvoice.Currency,
            TotalAmount = effectiveTotalAmount,
            Payload = storedInvoice.Payload,
            Info = requestedInfo,
            ShippingOptionId = shippingOptionId,
            Charge = new TPaymentCharge { Id = chargeId, ProviderChargeId = chargeId },
            // The first payment of a subscription is the first payment of a recurring one.
            RecurringInit = invoiceDetails.Recurring || subscriptionUntilDate.HasValue,
            SubscriptionUntilDate = subscriptionUntilDate
        };

        await messageAppService.SendMessageAsync([
            new SendMessageInput(
                // Its own request: a send saga is keyed by the request id, so a second message sent on the
                // caller's request would merge into the first one and be lost.
                input.ToRequestInfo() with { ReqMsgId = 0, RequestId = Guid.NewGuid() },
                input.UserId,
                new Peer(PeerType.User, storedInvoice.BotId),
                string.Empty,
                Random.Shared.NextInt64(),
                sendMessageType: SendMessageType.MessageService,
                messageType: MessageType.Text,
                messageAction: action,
                messageId: receiptMessageId,
                inputReplyTo: buyerInvoiceMessage == null
                    ? null
                    : new TInputReplyToMessage { ReplyToMsgId = buyerInvoiceMessage.MessageId })
        ]);

        if (buyerInvoiceMessage != null)
        {
            await InvoiceReceiptPublisher.PublishToAllCopiesAsync(
                commandBus,
                queryProcessor,
                buyerInvoiceMessage,
                input.ToRequestInfo() with { ReqMsgId = 0 },
                receiptMessageId);
        }

        await PaymentReceiptHelper.SaveAsync(mongoDatabase, new PaymentReceiptDocument
        {
            Id = PaymentReceiptHelper.MakeId(input.UserId, receiptMessageId),
            OwnerPeerId = input.UserId,
            MsgId = receiptMessageId,
            BotId = storedInvoice.BotId,
            BuyerUserId = input.UserId,
            Date = DateTime.UtcNow.ToTimestamp(),
            Title = storedInvoice.Title,
            Description = storedInvoice.Description,
            Photo = storedInvoice.Photo,
            Invoice = storedInvoice.Invoice,
            Currency = storedInvoice.Currency,
            TotalAmount = effectiveTotalAmount,
            TransactionId = chargeId,
            Info = requestedInfo?.ToBytes(),
            ShippingOptionId = shippingOptionId,
            CredentialsTitle = string.IsNullOrEmpty(credentialsTitle) ? null : credentialsTitle,
            InvoiceSlug = storedInvoice.Slug
        });

    }

    internal static (long Amount, int Nanos) NetSale(long gross, long affiliate, bool threaded)
    {
        var net = gross - (decimal)affiliate - (threaded ? gross * 0.15m : 0m);
        if (net < 0) RpcErrors.RpcErrors400.CurrencyTotalAmountInvalid.ThrowRpcError();
        return ((long)net, (int)((net % 1) * 1_000_000_000));
    }

    private IMongoCollection<BsonDocument> Claims => mongoDatabase.GetCollection<BsonDocument>("bot-stars-charges");

    private async Task<bool> ClaimAsync(string key)
    {
        try
        {
            await Claims.InsertOneAsync(new BsonDocument { { "_id", key }, { "CreatedAt", DateTime.UtcNow } });
            return true;
        }
        catch (MongoWriteException failure) when (failure.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    private Task ReleaseClaimAsync(string key) => Claims.DeleteOneAsync(new BsonDocument("_id", key));

    public async Task<BotRenewalResult> RenewSubscriptionAsync(StarsSubscriptionDocument subscription)
    {
        var userId = subscription.UserId;
        var botId = subscription.PeerId;
        var amount = subscription.Amount;
        var threaded = (await BotForumSettings.GetAsync(mongoDatabase, botId)).View;
        var (net, nanos) = NetSale(amount, 0, threaded);
        var key = $"renew:{subscription.Id}:{subscription.UntilDate}";
        var storedInvoice = await BotInvoiceHelper.FindBySlugAsync(mongoDatabase, subscription.InvoiceSlug);
        if (storedInvoice?.BotId != botId)
        {
            storedInvoice = null;
        }
        var payload = await StarsSubscriptionService.OriginalPayloadAsync(mongoDatabase, subscription) ?? storedInvoice?.Payload;
        if (payload == null)
        {
            logger.LogWarning("Cannot renew bot subscription {SubscriptionId}: original invoice payload missing", subscription.Id);
            return BotRenewalResult.MissingInvoice;
        }

        if (!await ClaimAsync(key)) return BotRenewalResult.AlreadyClaimed;
        if (!await StarsBalanceHelper.TryDebitAsync(mongoDatabase, userId, amount))
        {
            await ReleaseClaimAsync(key);
            return BotRenewalResult.InsufficientBalance;
        }

        await StarsBalanceHelper.CreditSaleAsync(mongoDatabase, botId, net, nanos);
        var photo = storedInvoice != null ? BotInvoiceHelper.ReadPhoto(storedInvoice) : null;
        var description = string.IsNullOrEmpty(storedInvoice?.Description) ? null : storedInvoice.Description;
        var chargeId = StarsBalanceHelper.NewTransactionId();

        await StarsBalanceHelper.AddTransactionAsync(
            mongoDatabase, userId, -amount, title: subscription.Title, description: description, photo: photo,
            peerUserId: botId, transactionId: chargeId,
            subscriptionId: subscription.Id, subscriptionPeriod: subscription.Period);
        await StarsBalanceHelper.AddTransactionAsync(
            mongoDatabase, botId, net, nanos: nanos, grossStars: threaded ? amount : null,
            title: subscription.Title, description: description, photo: photo,
            peerUserId: userId, transactionId: chargeId, botPayload: payload,
            subscriptionId: subscription.Id, subscriptionPeriod: subscription.Period);

        // Same rule as channel subscriptions: renewing before the period ran out extends it, renewing
        // afterwards (during the retry window) starts a fresh period from now.
        var now = DateTime.UtcNow.ToTimestamp();
        var untilDate = subscription.UntilDate > now ? subscription.UntilDate + subscription.Period : now + subscription.Period;
        await starsSubscriptionService.ExtendAsync(subscription.Id, untilDate);

        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, userId);
        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, botId);
        await BalancePushHelper.PushBotRevenueStatusAsync(objectMessageSender, mongoDatabase, botId, ChannelRevenueHelper.StarsCurrency);

        var receiptMessageId = (int)await idGenerator.NextIdAsync(IdType.MessageId, userId);
        var requestInfo = StarsSubscriptionJoinUpdates.Detached(RequestInfo.Empty with
        {
            UserId = userId,
            Layer = MyTelegramConsts.Layer,
            Date = now,
            DeviceType = DeviceType.Android
        });

        await messageAppService.SendMessageAsync([
            new SendMessageInput(
                requestInfo,
                userId,
                new Peer(PeerType.User, botId),
                string.Empty,
                Random.Shared.NextInt64(),
                sendMessageType: SendMessageType.MessageService,
                messageType: MessageType.Text,
                messageAction: new TMessageActionPaymentSentMe
                {
                    Currency = BotInvoiceHelper.StarsCurrency,
                    TotalAmount = amount,
                    Payload = payload,
                    Charge = new TPaymentCharge { Id = chargeId, ProviderChargeId = chargeId },
                    RecurringUsed = true,
                    SubscriptionUntilDate = untilDate
                },
                messageId: receiptMessageId)
        ]);

        if (storedInvoice != null)
        {
            await PaymentReceiptHelper.SaveAsync(mongoDatabase, new PaymentReceiptDocument
            {
                Id = PaymentReceiptHelper.MakeId(userId, receiptMessageId),
                OwnerPeerId = userId,
                MsgId = receiptMessageId,
                BotId = botId,
                BuyerUserId = userId,
                Date = now,
                Title = storedInvoice.Title,
                Description = storedInvoice.Description,
                Photo = storedInvoice.Photo,
                Invoice = storedInvoice.Invoice,
                Currency = storedInvoice.Currency,
                TotalAmount = amount,
                TransactionId = chargeId,
                InvoiceSlug = storedInvoice.Slug
            });
        }

        logger.LogInformation("Renewed bot subscription {SubscriptionId} for {Amount} stars, next renewal at {UntilDate}",
            subscription.Id, amount, untilDate);

        return BotRenewalResult.Renewed;
    }
}
