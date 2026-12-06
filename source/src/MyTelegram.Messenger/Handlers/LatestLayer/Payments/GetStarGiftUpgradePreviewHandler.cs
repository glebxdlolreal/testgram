using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Sample collectible attributes and the upgrade price schedule of a gift type. The price here is
/// flat, so both schedules hold the single current price.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getStarGiftUpgradePreview"/> </c></para>
/// </summary>
internal sealed class GetStarGiftUpgradePreviewHandler(IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<RequestGetStarGiftUpgradePreview, IStarGiftUpgradePreview>
{
    protected override async Task<IStarGiftUpgradePreview> HandleCoreAsync(IRequestInput input, RequestGetStarGiftUpgradePreview obj)
    {
        var gift = await mongoDatabase.GetCollection<StarGiftDocument>("star-gifts")
            .Find(d => d.GiftId == obj.GiftId).FirstOrDefaultAsync();
        if (gift?.UpgradeStars is not > 0)
        {
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
        }

        var price = new TStarGiftUpgradePrice { Date = CurrentDate, UpgradeStars = gift!.UpgradeStars!.Value };
        return new TStarGiftUpgradePreview
        {
            SampleAttributes = await UpgradeAttributeHelper.GetSampleAsync(mongoDatabase, gift),
            Prices = [price],
            NextPrices = [price],
        };
    }
}
