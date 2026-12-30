using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// See https://corefork.telegram.org/method/payments.displayStarGift
/// </summary>
internal sealed class DisplayStarGiftHandler(IGiftChainService chain)
    : RpcResultObjectHandler<RequestDisplayStarGift, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestDisplayStarGift obj)
    {
        if (string.IsNullOrWhiteSpace(obj.Slug)) StarGiftErrors.NotFound();
        await chain.Display(input, obj);
        return new TBoolTrue();
    }
}
