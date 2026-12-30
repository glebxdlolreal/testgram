using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.tonConnectSubmitResponse</summary>
internal sealed class TonConnectSubmitResponseHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestTonConnectSubmitResponse, IBool>
{
    protected override Task<IBool> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestTonConnectSubmitResponse obj) =>
        wallets.TonConnectSubmitResponse(input, obj);
}
