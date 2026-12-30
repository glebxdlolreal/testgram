using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// See https://corefork.telegram.org/method/payments.depositStarGift
/// </summary>
internal sealed class DepositStarGiftHandler(IGiftChainService chain)
    : RpcResultObjectHandler<RequestDepositStarGift, IStarGiftDepositPayload>
{
    protected override async Task<IStarGiftDepositPayload> HandleCoreAsync(IRequestInput input, RequestDepositStarGift obj)
    {
        if (string.IsNullOrWhiteSpace(obj.Slug)) StarGiftErrors.NotFound();
        return await chain.Deposit(input, obj);
    }
}
