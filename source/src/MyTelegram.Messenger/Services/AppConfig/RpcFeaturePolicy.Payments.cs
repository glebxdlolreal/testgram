using MyTelegram.Messenger.Services.StarGifts;
using P = MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Services.AppConfig;

public sealed partial class RpcFeaturePolicy
{
    private async ValueTask CheckPaymentAsync(IRequestInput input, IObject request)
    {
        var invoice = request switch
        {
            P.RequestGetPaymentForm form => form.Invoice,
            P.RequestValidateRequestedInfo info => info.Invoice,
            P.RequestSendPaymentForm form => form.Invoice,
            P.RequestSendStarsForm form => form.Invoice,
            _ => null
        };
        var purpose = request switch
        {
            P.RequestCanPurchaseStore store => store.Purpose,
            P.RequestAssignAppStoreTransaction store => store.Purpose,
            P.RequestAssignPlayMarketTransaction store => store.Purpose,
            P.RequestLaunchPrepaidGiveaway launch => launch.Purpose,
            _ => invoice switch
            {
                TInputInvoiceStars purchase => purchase.Purpose,
                TInputInvoicePremiumGiftCode code => code.Purpose,
                TInputInvoicePremiumAuthCode auth => auth.Purpose,
                _ => null
            }
        };

        // Buying Stars and spending an existing balance have separate permissions.
        if (request is P.RequestGetStarsTopupOptions or P.RequestGetStarsGiftOptions or P.RequestGetStarsGiveawayOptions ||
            purpose is TInputStorePaymentStarsGift or TInputStorePaymentStarsGiveaway or TInputStorePaymentStarsTopup)
            await stars.EnsureAllowedAsync(input.UserId);
        if (request is P.RequestGetStarsGiftOptions || purpose is TInputStorePaymentStarsGift)
            Require("stars_gifts_enabled", RpcErrors.RpcErrors400.UserGiftUnavailable);
        if (purpose is TInputStorePaymentStarsTopup { SpendPurposePeer: not null })
            RequireUnblocked("stars_spend_topup_invoice_disabled", RpcErrors.RpcErrors406.PaymentUnsupported);

        if (request is P.RequestGetPremiumGiftCodeOptions or P.RequestApplyGiftCode ||
            invoice is TInputInvoicePremiumGiftStars or TInputInvoicePremiumGiftCode ||
            purpose is TInputStorePaymentPremiumSubscription or TInputStorePaymentGiftPremium
                or TInputStorePaymentPremiumGiftCode or TInputStorePaymentPremiumGiveaway)
            await premium.EnsureAllowedAsync(input.UserId);

        if (request is P.RequestGetPremiumGiftCodeOptions or P.RequestGetStarsGiveawayOptions or P.RequestLaunchPrepaidGiveaway ||
            purpose is TInputStorePaymentPremiumGiveaway or TInputStorePaymentStarsGiveaway or TInputStorePaymentPremiumGiftCode)
        {
            Require("giveaway_gifts_purchase_available");
            // help.getAppConfig also switches giveaways off for Premium-blocked accounts.
            if (request is P.RequestGetStarsGiveawayOptions || purpose is TInputStorePaymentStarsGiveaway)
                await premium.EnsureAllowedAsync(input.UserId);
        }

        if (invoice is TInputInvoiceStarGift or TInputInvoiceStarGiftUpgrade or TInputInvoiceStarGiftTransfer
            or TInputInvoiceStarGiftResale or TInputInvoiceStarGiftPrepaidUpgrade or TInputInvoiceStarGiftDropOriginalDetails
            or TInputInvoiceStarGiftAuctionBid || IsGiftRequest(request))
            RequireUnblocked("stargifts_blocked", RpcErrors.RpcErrors400.StargiftInvalid);

        if (invoice is TInputInvoiceStarGiftResale resale && !StarGiftLimits.IsResaleAllowed(resale.Ton, config))
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();

        switch (request)
        {
            case P.RequestGetStarsRevenueWithdrawalUrl or P.RequestWithdrawStarsRevenueToWallet:
                Require("channel_revenue_withdrawal_enabled", RpcErrors.RpcErrors400.Unsupported);
                break;
            case P.RequestConnectStarRefBot or P.RequestGetSuggestedStarRefBots:
                Require("starref_connect_allowed", RpcErrors.RpcErrors400.BotInvalid);
                break;
            case P.RequestGetResaleStarGifts { FragmentOnly: true }:
                Require("stargifts_fragment_resale_enabled");
                break;
            case P.RequestBuyStarGiftOnchain:
                Require("stars_resale_ton_topup_enabled");
                break;
            case P.RequestUpdateStarGiftOnchainPrice or P.RequestCancelStarGiftOnchainSale:
                Require("stargifts_fixed_sale_enabled");
                break;
            case P.RequestSendStarGiftOnchainOffer or P.RequestAcceptStarGiftOnchainOffer
                or P.RequestDeclineStarGiftOnchainOffer or P.RequestCancelStarGiftOnchainOffer:
                Require("onchain_stargift_offers_enabled");
                break;
        }
    }

    private static bool IsGiftRequest(IObject request) => request is
        P.RequestGetStarGifts or P.RequestSaveStarGift or P.RequestConvertStarGift or P.RequestGetStarGiftUpgradePreview
        or P.RequestUpgradeStarGift or P.RequestTransferStarGift or P.RequestGetUniqueStarGift or P.RequestGetSavedStarGifts
        or P.RequestGetSavedStarGift or P.RequestGetStarGiftWithdrawalUrl or P.RequestToggleChatStarGiftNotifications
        or P.RequestToggleStarGiftsPinnedToTop or P.RequestGetResaleStarGifts or P.RequestUpdateStarGiftPrice
        or P.RequestCreateStarGiftCollection or P.RequestUpdateStarGiftCollection or P.RequestReorderStarGiftCollections
        or P.RequestDeleteStarGiftCollection or P.RequestGetStarGiftCollections or P.RequestGetUniqueStarGiftValueInfo
        or P.RequestCheckCanSendGift or P.RequestGetStarGiftAuctionState or P.RequestGetStarGiftAuctionAcquiredGifts
        or P.RequestGetStarGiftActiveAuctions or P.RequestResolveStarGiftOffer or P.RequestSendStarGiftOffer
        or P.RequestGetStarGiftUpgradeAttributes or P.RequestGetCraftStarGifts or P.RequestCraftStarGift
        or P.RequestWithdrawStarGift or P.RequestDepositStarGift or P.RequestDisplayStarGift or P.RequestDeleteStarGift
        or P.RequestBuyStarGiftOnchain or P.RequestUpdateStarGiftOnchainPrice or P.RequestCancelStarGiftOnchainSale
        or P.RequestSendStarGiftOnchainOffer or P.RequestAcceptStarGiftOnchainOffer or P.RequestDeclineStarGiftOnchainOffer
        or P.RequestCancelStarGiftOnchainOffer or P.RequestGetResaleStarGiftsMerged;
}
