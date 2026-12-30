using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>See <a href="https://corefork.telegram.org/method/payments.getResaleStarGiftsMerged"/></summary>
internal sealed class GetResaleStarGiftsMergedHandler(IStarGiftResaleService service)
    : RpcResultObjectHandler<RequestGetResaleStarGiftsMerged, IResaleStarGifts>
{
    protected override Task<IResaleStarGifts> HandleCoreAsync(IRequestInput input, RequestGetResaleStarGiftsMerged obj)
    {
        return service.SearchAsync(input, obj);
    }
}
