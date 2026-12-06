using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Not yet finished auctions the caller has bid on, for the chat-list auction badge.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getStarGiftActiveAuctions"/> </c></para>
/// </summary>
internal sealed class GetStarGiftActiveAuctionsHandler(IStarGiftAuctionService auctions)
    : RpcResultObjectHandler<RequestGetStarGiftActiveAuctions, IStarGiftActiveAuctions>, IObjectHandler
{
    protected override Task<IStarGiftActiveAuctions> HandleCoreAsync(IRequestInput input, RequestGetStarGiftActiveAuctions obj) =>
        auctions.GetActiveAsync(input, obj.Hash);
}
