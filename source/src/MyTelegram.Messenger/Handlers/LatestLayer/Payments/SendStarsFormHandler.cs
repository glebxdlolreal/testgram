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
    IStarGiftAuctionService starGiftAuctionService) : RpcResultObjectHandler<RequestSendStarsForm, IPaymentResult>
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
        if (obj.Invoice is TInputInvoiceMessage paidMediaInvoice && await IsPaidMediaInvoiceAsync(input, paidMediaInvoice))
            return await HandlePaidMediaPaymentAsync(input, paidMediaInvoice);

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

        if (obj.Invoice is TInputInvoiceStarGift or TInputInvoiceStarGiftUpgrade or TInputInvoiceStarGiftPrepaidUpgrade
            or TInputInvoiceStarGiftDropOriginalDetails or TInputInvoiceStarGiftTransfer or TInputInvoiceStarGiftResale
            or TInputInvoiceStarGiftAuctionBid)
        {
            return await PayStarGiftInvoiceAsync(input, obj);
        }

        // Nothing above matched, so this is an invoice type this server cannot settle. Report it as an
        // RPC error rather than letting an internal exception reach the client.
        RpcErrors.RpcErrors400.BotInvoiceInvalid.ThrowRpcError();
        return null!;
    }

    /// <summary>
    /// Gift invoices: the form issued by getPaymentForm is consumed for the current price, then the
    /// purchase is settled by the gift services. A null result means the RPC answer is produced by
    /// the gift service message (wrapped in payments.paymentResult), which clients read the new
    /// collectible from. See https://corefork.telegram.org/api/gifts
    /// </summary>
    private async Task<IPaymentResult> PayStarGiftInvoiceAsync(IRequestInput input, RequestSendStarsForm obj)
    {
        long price;
        switch (obj.Invoice)
        {
            case TInputInvoiceStarGift g:
            {
                var recipient = await starGiftPurchaseService.ResolveRecipientAsync(input, g.Peer);
                price = starGiftPurchaseService.PriceOf(await starGiftPurchaseService.ValidateAsync(input, g, recipient), g);
                break;
            }
            case TInputInvoiceStarGiftUpgrade u:
                price = await starGiftCollectibleService.UpgradePriceAsync(input, u.Stargift);
                break;
            case TInputInvoiceStarGiftPrepaidUpgrade p:
                price = await starGiftCollectibleService.PrepaidUpgradePriceAsync(input, p.Peer, p.Hash);
                break;
            case TInputInvoiceStarGiftDropOriginalDetails d:
                price = await starGiftCollectibleService.DropOriginalDetailsPriceAsync(input, d.Stargift);
                break;
            case TInputInvoiceStarGiftResale r:
                price = (await starGiftCollectibleService.ResalePriceAsync(input, r.Slug, r.Ton)).Price;
                break;
            case TInputInvoiceStarGiftAuctionBid bid:
                price = await starGiftAuctionService.BidPriceAsync(input, bid);
                break;
            default:
                price = 0;
                break;
        }

        await StarGiftPaymentForms.ConsumeAsync(mongoDatabase, input.UserId, obj.FormId, obj.Invoice, price);
        try
        {
            IUpdates? updates = obj.Invoice switch
            {
                TInputInvoiceStarGift g => (await starGiftPurchaseService.SendAsync(input, g) as TPaymentResult)?.Updates,
                TInputInvoiceStarGiftUpgrade u => await starGiftCollectibleService.UpgradeAsync(input, u.Stargift, u.KeepOriginalDetails, viaPaymentForm: true),
                TInputInvoiceStarGiftPrepaidUpgrade p => await starGiftCollectibleService.PrepayUpgradeAsync(input, p.Peer, p.Hash),
                TInputInvoiceStarGiftDropOriginalDetails d => await starGiftCollectibleService.DropOriginalDetailsAsync(input, d.Stargift),
                TInputInvoiceStarGiftTransfer t => await starGiftCollectibleService.TransferAsync(input, t.Stargift, t.ToId, viaPaymentForm: true),
                TInputInvoiceStarGiftResale r => await starGiftCollectibleService.BuyResaleAsync(input, r.Slug, r.Ton, r.ToId),
                TInputInvoiceStarGiftAuctionBid bid => (await starGiftAuctionService.PlaceBidAsync(input, bid) as TPaymentResult)?.Updates,
                _ => null
            };

            return updates == null ? null! : new TPaymentResult { Updates = updates };
        }
        catch
        {
            await StarGiftPaymentForms.ReleaseAsync(mongoDatabase, obj.FormId);
            throw;
        }
    }

    private async Task<bool> IsPaidMediaInvoiceAsync(IRequestInput input, TInputInvoiceMessage invoiceMessage)
    {
        return await PaidMediaHelper.ResolveInvoiceAsync(mongoDatabase, peerHelper, input, invoiceMessage) != null;
    }

    private async Task<IPaymentResult> HandlePaidMediaPaymentAsync(IRequestInput input, TInputInvoiceMessage invoiceMessage)
    {
        var context = await PaidMediaHelper.ResolveInvoiceAsync(mongoDatabase, peerHelper, input, invoiceMessage);
        if (context == null)
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();

        var doc = context.Document;
        var revealed = PaidMediaHelper.ToRevealedExtendedMedia(doc.ExtendedMedia);
        if (!PaidMediaHelper.IsPurchasedBy(doc, input.UserId))
        {
            var balance = await StarsBalanceHelper.GetBalanceAsync(mongoDatabase, input.UserId);
            if (balance < doc.StarsAmount)
                RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();

            await StarsBalanceHelper.DebitOrThrowAsync(mongoDatabase, input.UserId, doc.StarsAmount);
            await PaidMediaHelper.MarkPurchasedAsync(mongoDatabase, doc, input.UserId);

            var queryProcessor = services.GetRequiredService<IQueryProcessor>();
            var txMedia = PaidMediaHelper.ToTransactionExtendedMedia(doc.ExtendedMedia);
            await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, input.UserId, -doc.StarsAmount,
                peerChannelId: doc.ChannelId, title: "Paid media", msgId: doc.MsgId, extendedMedia: txMedia);

            var sender = await queryProcessor.ProcessAsync(new GetUserByIdQuery(doc.SenderUserId));
            if (sender?.Bot == true)
            {
                await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, doc.SenderUserId, doc.StarsAmount);
                await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, doc.SenderUserId, doc.StarsAmount,
                    peerChannelId: doc.ChannelId, title: "Paid media", msgId: doc.MsgId, extendedMedia: txMedia);
                await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, doc.SenderUserId);
            }
            else
            {
                await ChannelRevenueHelper.CreditAsync(mongoDatabase, doc.ChannelId, ChannelRevenueHelper.StarsCurrency,
                    doc.StarsAmount, sourceUserId: input.UserId, title: "Paid media", msgId: doc.MsgId, extendedMedia: txMedia);

                var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(doc.ChannelId));
                if (channel != null)
                {
                    await BalancePushHelper.PushChannelRevenueStatusAsync(objectMessageSender, mongoDatabase,
                        doc.ChannelId, PeerType.Channel, channel.CreatorId, ChannelRevenueHelper.StarsCurrency);
                }
            }
            await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, input.UserId);

            var update = new TUpdateMessageExtendedMedia
            {
                Peer = context.DisplayPeer.ToPeer(),
                MsgId = context.DisplayMsgId,
                ExtendedMedia = revealed
            };
            await objectMessageSender.PushMessageToPeerAsync(input.UserId.ToUserPeer(), new TUpdates
            {
                Updates = new TVector<IUpdate> { update },
                Users = new TVector<IUser>(),
                Chats = new TVector<IChat>(),
                Date = DateTime.UtcNow.ToTimestamp(),
                Seq = 0
            }, pts: 0);

            if (!string.IsNullOrEmpty(doc.Payload) && sender?.Bot == true)
            {
                var qts = await PaidMediaHelper.NextQtsAsync(mongoDatabase, doc.SenderUserId);
                await objectMessageSender.PushMessageToPeerAsync(doc.SenderUserId.ToUserPeer(), new TUpdates
                {
                    Updates = new TVector<IUpdate>
                    {
                        new TUpdateBotPurchasedPaidMedia { UserId = input.UserId, Payload = doc.Payload!, Qts = qts }
                    },
                    Users = new TVector<IUser>(),
                    Chats = new TVector<IChat>(),
                    Date = DateTime.UtcNow.ToTimestamp(),
                    Seq = 0
                }, pts: 0);
            }
        }

        return new TPaymentResult
        {
            Updates = new TUpdates
            {
                Updates = new TVector<IUpdate>
                {
                    new TUpdateMessageExtendedMedia
                    {
                        Peer = context.DisplayPeer.ToPeer(),
                        MsgId = context.DisplayMsgId,
                        ExtendedMedia = revealed
                    }
                },
                Users = new TVector<IUser>(),
                Chats = new TVector<IChat>(),
                Date = DateTime.UtcNow.ToTimestamp(),
                Seq = 0
            }
        };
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
        var command = new ImportChatInviteCommand(
            ChatInviteId.Create(chatInviteReadModel.PeerId, chatInviteReadModel.InviteId),
            StarsSubscriptionJoinUpdates.Detached(input.ToRequestInfo()),
            ChatInviteRequestState.NoApprovalRequired,
            DateTime.UtcNow.ToTimestamp(),
            subscription!.UntilDate);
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
