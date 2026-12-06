using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Gifts the caller won in an auction.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getStarGiftAuctionAcquiredGifts"/> </c></para>
/// </summary>
internal sealed class GetStarGiftAuctionAcquiredGiftsHandler(IStarGiftAuctionService auctions)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetStarGiftAuctionAcquiredGifts, MyTelegram.Schema.Payments.IStarGiftAuctionAcquiredGifts>, IObjectHandler
{
    protected override Task<MyTelegram.Schema.Payments.IStarGiftAuctionAcquiredGifts> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetStarGiftAuctionAcquiredGifts obj) =>
        auctions.GetAcquiredAsync(input, obj.GiftId);
}
