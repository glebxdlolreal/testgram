using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Toncenter;

/// <summary>See https://corefork.telegram.org/method/toncenter.getStreamingUrl</summary>
internal sealed class GetStreamingUrlHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Toncenter.RequestGetStreamingUrl, Schema.Toncenter.IStreamingUrl>
{
    protected override Task<Schema.Toncenter.IStreamingUrl> HandleCoreAsync(IRequestInput input, Schema.Toncenter.RequestGetStreamingUrl obj) =>
        wallets.GetStreamingUrl(input, obj);
}
