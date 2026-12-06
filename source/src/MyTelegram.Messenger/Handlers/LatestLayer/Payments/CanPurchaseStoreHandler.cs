using MyTelegram.Messenger.Services.Giveaways;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.Premium;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;
/// <summary>
/// Checks whether a purchase is possible. Must be called before in-store purchase, official apps only.
/// Possible errors
/// Code Type Description
/// 400 INPUT_PURPOSE_INVALID The specified payment purpose is invalid.
/// 406 PREMIUM_CURRENTLY_UNAVAILABLE You cannot currently purchase a Premium subscription.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.canPurchaseStore"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
///
/// <para>Premium purposes are refused for an account Premium is off sale for
/// (<see cref="IPremiumPurchaseGate"/>), Stars giveaway purposes for an account Stars are off sale for
/// (<see cref="IStarsPurchaseGate"/>), and giveaway/gift-code parameters are validated up front.</para>
/// </remarks>
internal sealed class CanPurchaseStoreHandler(
    IPremiumPurchaseGate premiumPurchaseGate,
    IStarsPurchaseGate starsPurchaseGate,
    IPeerHelper peerHelper,
    IGiveawayValidator giveawayValidator)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestCanPurchaseStore, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestCanPurchaseStore obj)
    {
        switch (obj.Purpose)
        {
            case TInputStorePaymentPremiumSubscription:
                await premiumPurchaseGate.EnsureAllowedAsync(input.UserId);
                break;

            case TInputStorePaymentPremiumGiveaway premiumGiveaway:
                await premiumPurchaseGate.EnsureAllowedAsync(input.UserId);
                await giveawayValidator.ValidatePremiumGiveawayAsync(input, premiumGiveaway, winners: 1, months: 3,
                    requireCatalogOption: false);
                break;

            case TInputStorePaymentStarsGiveaway starsGiveaway:
                await starsPurchaseGate.EnsureAllowedAsync(input.UserId);
                await giveawayValidator.ValidateStarsGiveawayAsync(input, starsGiveaway, requireCatalogOption: true);
                break;

            case TInputStorePaymentStarsTopup:
                await starsPurchaseGate.EnsureAllowedAsync(input.UserId);
                break;

            case TInputStorePaymentStarsGift starsGift:
                await starsPurchaseGate.EnsureAllowedAsync(input.UserId, ResolveUser(input, starsGift.UserId));
                break;

            case TInputStorePaymentGiftPremium gift:
                await premiumPurchaseGate.EnsureAllowedAsync(input.UserId, ResolveUser(input, gift.UserId));
                break;

            case TInputStorePaymentPremiumGiftCode giftCode:
                var validated = await giveawayValidator.ValidatePremiumGiftCodeAsync(input, giftCode);
                await premiumPurchaseGate.EnsureAllowedAsync([input.UserId, .. validated.RecipientUserIds]);
                break;

            default:
                RpcErrors.RpcErrors400.InputPurposeInvalid.ThrowRpcError();
                break;
        }

        return new TBoolTrue();
    }

    private long ResolveUser(IRequestInput input, IInputUser user) =>
        user is TInputUserSelf ? input.UserId : peerHelper.GetPeer(user, input.UserId).PeerId;
}
