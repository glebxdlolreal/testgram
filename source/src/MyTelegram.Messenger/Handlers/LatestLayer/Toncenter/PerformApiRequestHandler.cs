using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Toncenter;

/// <summary>See https://core.telegram.org/method/toncenter.performApiRequest</summary>
internal sealed class PerformApiRequestHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Toncenter.RequestPerformApiRequest, Schema.Toncenter.IApiResponse>
{
    protected override Task<Schema.Toncenter.IApiResponse> HandleCoreAsync(IRequestInput input, Schema.Toncenter.RequestPerformApiRequest obj) =>
        wallets.PerformApiRequest(input, obj);
}
