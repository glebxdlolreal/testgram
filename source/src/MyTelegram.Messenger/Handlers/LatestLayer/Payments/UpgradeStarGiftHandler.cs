using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Upgrade a received gift whose upgrade was already paid for (by the sender or someone else).
/// Upgrades that still have to be paid go through <c>inputInvoiceStarGiftUpgrade</c>.
/// The RPC result is produced by the upgrade service message, which tdlib requires to find there.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.upgradeStarGift"/> </c></para>
/// </summary>
internal sealed class UpgradeStarGiftHandler(IStarGiftCollectibleService collectibles)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestUpgradeStarGift, IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestUpgradeStarGift obj) =>
        await collectibles.UpgradeAsync(input, obj.Stargift, obj.KeepOriginalDetails, viaPaymentForm: false) ?? null!;
}
