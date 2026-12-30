using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>See <a href="https://corefork.telegram.org/method/payments.getResaleStarGifts"/></summary>
internal sealed class GetResaleStarGiftsHandler(IStarGiftResaleService service)
    : RpcResultObjectHandler<RequestGetResaleStarGifts, IResaleStarGifts>
{
    protected override Task<IResaleStarGifts> HandleCoreAsync(IRequestInput input, RequestGetResaleStarGifts obj)
    {
        if (obj.FragmentOnly) RpcErrors.RpcErrors400.Unsupported.ThrowRpcError();
        return service.SearchAsync(input, new RequestGetResaleStarGiftsMerged
        {
            GiftIds = [obj.GiftId], SortByPrice = obj.SortByPrice, SortByNum = obj.SortByNum,
            StarsOnly = obj.StarsOnly, TonOnly = obj.TonOnly, Attributes = obj.Attributes,
            AttributesHash = obj.AttributesHash, Offset = obj.Offset, Limit = obj.Limit
        }, obj.ForCraft, merged: false);
    }
}
