using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.tonConnectSubmitConnectResult</summary>
internal sealed class TonConnectSubmitConnectResultHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestTonConnectSubmitConnectResult, IBool>
{
    protected override Task<IBool> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestTonConnectSubmitConnectResult obj) =>
        wallets.TonConnectSubmitConnectResult(input, obj);
}
