using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Combine 1–4 collectibles of the same type into a new crafted collectible. The success rate is the
/// sum of the inputs' <c>craft_chance_permille</c>; all inputs burn. Success answers with the new
/// <c>messageActionStarGiftUnique{craft}</c>, failure with <c>updateStarGiftCraftFail</c>.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.craftStarGift"/> </c></para>
/// </summary>
internal sealed class CraftStarGiftHandler(IStarGiftCollectibleService collectibles)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestCraftStarGift, IUpdates>, IObjectHandler
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestCraftStarGift obj) =>
        await collectibles.CraftAsync(input, obj.Stargift ?? []) ?? null!;
}
