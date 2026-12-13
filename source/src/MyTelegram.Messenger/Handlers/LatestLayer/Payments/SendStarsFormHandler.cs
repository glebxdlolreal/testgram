using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.PaidMedia;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.StarsSubscriptions;
using MyTelegram.Schema.Payments;
using MyTelegram.Services.Services;
using MyTelegram.Domain.Aggregates.ChatInvite;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.Premium;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

internal sealed class SendStarsFormHandler(
    IMongoDatabase mongoDatabase,
    IMessageAppService messageAppService,
    IPeerHelper peerHelper,
    IServiceProvider services,
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IBotInvoicePaymentService botInvoicePaymentService,
    IStarsSubscriptionService starsSubscriptionService,
    IOptions<PremiumOptions> premiumOptions,
    IPremiumPurchaseGate premiumPurchaseGate,
    IPremiumGiftService premiumGiftService,
    IChatConverterService chatConverterService,
    IStarsSubscriptionFormService starsSubscriptionFormService,
    IStarGiftPurchaseService starGiftPurchaseService,
    IStarGiftCollectibleService starGiftCollectibleService,
    IStarGiftAuctionService starGiftAuctionService,
    IPaidMediaService paidMediaService) : RpcResultObjectHandler<RequestSendStarsForm, IPaymentResult>
{
    protected override async Task<IPaymentResult> HandleCoreAsync(IRequestInput input, RequestSendStarsForm obj)
    {
        var result = await PayAsync(input, obj);
        // Every Stars checkout moves the payer's balance; updateStarsBalance keeps the client's
        // wallet in sync without re-polling. See https://corefork.telegram.org/api/stars#balance-and-transaction-history
        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, input.UserId);
        return result;
    }

    private async Task<IPaymentResult> PayAsync(IRequestInput input, RequestSendStarsForm obj)
    {
        if (obj.Invoice is TInputInvoiceMessage paidMediaInvoice &&
            await paidMediaService.CanHandleInvoiceAsync(input, paidMediaInvoice))
        {
            return await paidMediaService.PayAsync(input, obj.FormId, paidMediaInvoice, pushBuyerStarsBalance: false);
        }

        // A Telegram Stars invoice never carries card credentials, so tdlib's send_payment_form routes
        // it here rather than to payments.sendPaymentForm — this is the path a bot invoice actually
        // takes from an official client. See https://corefork.telegram.org/api/payments#5-checkout
        if (obj.Invoice is TInputInvoiceMessage or TInputInvoiceSlug &&
            await botInvoicePaymentService.CanHandleAsync(input, obj.Invoice))
        {
            await ValidateBotSubscriptionFormAsync(input, obj);
            return await botInvoicePaymentService.PayAsync(input, obj.Invoice, requestedInfoId: null, shippingOptionId: null);
        }

        if (obj.Invoice is TInputInvoiceChatInviteSubscription subscriptionInvoice)
            return await HandleChatInviteSubscriptionAsync(input, obj.FormId, subscriptionInvoice);

        if (obj.Invoice is TInputInvoiceBusinessBotTransferStars transferInvoice)
            return await BusinessBotStarsTransfer.TransferAsync(mongoDatabase, objectMessageSender, input, transferInvoice);

        if (obj.Invoice is TInputInvoicePremiumGiftStars premiumStars)
        {
            return await HandlePremiumGiftStarsAsync(input, premiumStars);
        }

        if (StarGiftCheckout.Handles(obj.Invoice))
        {
            var checkout = new StarGiftCheckout(mongoDatabase, starGiftPurchaseService, starGiftCollectibleService, starGiftAuctionService);
            return await checkout.PayAsync(input, obj.FormId, obj.Invoice);
        }

        // Nothing above matched, so this is an invoice type this server cannot settle. Report it as an
        // RPC error rather than letting an internal exception reach the client.
        RpcErrors.RpcErrors400.BotInvoiceInvalid.ThrowRpcError();
        return null!;
    }

    /// <summary>
    /// Buys one period of a channel's Telegram Star subscription through a paid invite link, then
    /// joins the buyer to the channel.
    /// See https://corefork.telegram.org/api/invites#paid-invite-links
    /// </summary>
    private async Task<IPaymentResult> HandleChatInviteSubscriptionAsync(IRequestInput input, long formId, TInputInvoiceChatInviteSubscription invoice)
    {
        // The form id comes pre-generated in chatInvite.subscription_form_id (or from getPaymentForm).
        if (formId == 0)
        {
            RpcErrors.RpcErrors400.FormIdEmpty.ThrowRpcError();
        }

        if (string.IsNullOrEmpty(invoice.Hash))
        {
            RpcErrors.RpcErrors400.InviteHashEmpty.ThrowRpcError();
        }

        var chatInviteReadModel = await queryProcessor.ProcessAsync(new GetChatInviteByLinkQuery(invoice.Hash));
        if (chatInviteReadModel == null || chatInviteReadModel.Revoked)
        {
            RpcErrors.RpcErrors400.InviteHashInvalid.ThrowRpcError();
        }

        // Same rule as messages.checkChatInvite/importChatInvite: an expired link sells nothing.
        if (chatInviteReadModel!.ExpireDate is > 0 && chatInviteReadModel.ExpireDate.Value < DateTime.UtcNow.ToTimestamp())
        {
            RpcErrors.RpcErrors406.InviteHashExpired.ThrowRpcError();
        }

        if (chatInviteReadModel!.SubscriptionPricingAmount is not > 0 || chatInviteReadModel.SubscriptionPricingPeriod is not > 0)
        {
            RpcErrors.RpcErrors400.PricingChatInvalid.ThrowRpcError();
        }

        await starsSubscriptionFormService.ValidateForInviteAsync(formId, input.UserId, chatInviteReadModel.Link,
            chatInviteReadModel.SubscriptionPricingAmount!.Value);

        var channelReadModel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(chatInviteReadModel.PeerId));
        if (channelReadModel == null)
        {
            RpcErrors.RpcErrors400.ChannelIdInvalid.ThrowRpcError();
        }

        var channelMember = await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(chatInviteReadModel.PeerId, input.UserId));
        if (channelMember is { Left: false, Kicked: false })
        {
            RpcErrors.RpcErrors400.UserAlreadyParticipant.ThrowRpcError();
        }

        if (channelMember is { Kicked: true })
        {
            RpcErrors.RpcErrors400.InviteHashInvalid.ThrowRpcError();
        }

        // An unexpired subscription may be re-fulfilled without paying again.
        var subscription = await starsSubscriptionService.GetActiveSubscriptionAsync(input.UserId, chatInviteReadModel.PeerId);
        subscription ??= await starsSubscriptionService.ChargeAsync(input.UserId,
            chatInviteReadModel.PeerId,
            chatInviteReadModel.Link,
            chatInviteReadModel.SubscriptionPricingPeriod!.Value,
            chatInviteReadModel.SubscriptionPricingAmount!.Value,
            channelReadModel!.Title);

        if (subscription == null)
        {
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
        }

        // The join itself runs through the regular event-sourced import path, so membership,
        // dialogs and update pushes all behave exactly as for a free invite link.
        // Detached: this request is answered with payments.paymentResult below, so the import saga
        // must not send its own updates as a second rpc_result for the same msg_id.
        var channelHistoryMinId = channelReadModel.HiddenPreHistory ? channelReadModel.TopMessageId : 0;
        var command = new ImportChatInviteCommand(
            ChatInviteId.Create(chatInviteReadModel.PeerId, chatInviteReadModel.InviteId),
            StarsSubscriptionJoinUpdates.Detached(input.ToRequestInfo()),
            ChatInviteRequestState.NoApprovalRequired,
            DateTime.UtcNow.ToTimestamp(),
            subscription!.UntilDate,
            channelReadModel.TopMessageId,
            channelHistoryMinId);
        await commandBus.PublishAsync(command);

        var updates = await StarsSubscriptionJoinUpdates.BuildAsync(chatConverterService, input,
            chatInviteReadModel.PeerId, input.Layer);
        // The buyer's other sessions learn about the new channel too.
        await objectMessageSender.PushMessageToPeerAsync(new Peer(PeerType.User, input.UserId), updates,
            excludeAuthKeyId: input.PermAuthKeyId);

        return new TPaymentResult { Updates = updates };
    }

    /// <summary>
    /// A bot subscription is bought with the form getPaymentForm issued for its invoice link, so a
    /// stale form or a changed price is refused before anything is charged. One-off invoices keep
    /// accepting any form id. See https://corefork.telegram.org/api/subscriptions#bot-subscriptions
    /// </summary>
    private async Task ValidateBotSubscriptionFormAsync(IRequestInput input, RequestSendStarsForm obj)
    {
        if (obj.Invoice is not TInputInvoiceSlug slugInvoice)
        {
            return;
        }

        var storedInvoice = await BotInvoiceHelper.FindBySlugAsync(mongoDatabase, slugInvoice.Slug);
        if (storedInvoice == null)
        {
            return;
        }

        var invoice = BotInvoiceHelper.ReadInvoice(storedInvoice);
        if (invoice.SubscriptionPeriod.HasValue)
        {
            await starsSubscriptionFormService.ValidateForInvoiceAsync(obj.FormId, input.UserId, storedInvoice.Slug,
                BotInvoiceHelper.GetTotalAmount(invoice));
        }
    }

    /// <summary>
    /// Gifts Telegram Premium paid for with Stars, the flow unofficial clients are told to use.
    /// See https://corefork.telegram.org/api/premium#gifting-telegram-premium
    /// </summary>
    private async Task<IPaymentResult> HandlePremiumGiftStarsAsync(IRequestInput input, TInputInvoicePremiumGiftStars invoice)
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

        if (recipientUserId != input.UserId)
        {
            // Premium cannot be gifted to bots or system accounts (official clients refuse this UI-side too).
            await PeerKindHelper.EnsureNotBotOrSystemAsync(queryProcessor, recipientUserId);

            // globalPrivacySettings.disallowed_gifts.disallow_premium_gifts, shown to others in userFull.
            var privacy = await queryProcessor.ProcessAsync(new GetGlobalPrivacySettingsQuery(recipientUserId));
            if (privacy?.DisallowPremiumGifts == true)
            {
                RpcErrors.RpcErrors403.UserPrivacyRestricted.ThrowRpcError();
            }
        }

        // Neither side may be one Premium is off sale for: a blocked account cannot be gifted to either.
        await premiumPurchaseGate.EnsureAllowedAsync(input.UserId, recipientUserId);

        var price = period!.AmountStars;
        if (!await StarsBalanceHelper.TryDebitAsync(mongoDatabase, input.UserId, price))
        {
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
        }

        try
        {
            await premiumGiftService.DeliverAsync(input, recipientUserId, invoice.Months, "XTR", price, invoice.Message, "gift-stars");
        }
        catch
        {
            // Nothing was delivered, so nothing is owed.
            await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, input.UserId, price);
            throw;
        }

        await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, input.UserId, -price,
            title: $"Premium gift ({invoice.Months} months)", peerUserId: recipientUserId, premiumGiftMonths: invoice.Months);
        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, input.UserId);

        // The service message reaches the chat through the usual push once it is created.
        return new TPaymentResult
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
}
