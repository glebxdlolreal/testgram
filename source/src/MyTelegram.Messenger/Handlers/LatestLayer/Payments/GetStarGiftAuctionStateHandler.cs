using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// State of a gift auction; also (re)subscribes the caller to its live updates for <c>timeout</c> seconds.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getStarGiftAuctionState"/> </c></para>
/// </summary>
internal sealed class GetStarGiftAuctionStateHandler(IStarGiftAuctionService auctions)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetStarGiftAuctionState, MyTelegram.Schema.Payments.IStarGiftAuctionState>, IObjectHandler
{
    protected override Task<MyTelegram.Schema.Payments.IStarGiftAuctionState> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetStarGiftAuctionState obj) =>
        auctions.GetStateAsync(input, obj.Auction, obj.Version);
}
