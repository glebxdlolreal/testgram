using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.tonConnectCloseSession</summary>
internal sealed class TonConnectCloseSessionHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestTonConnectCloseSession, IBool>
{
    protected override Task<IBool> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestTonConnectCloseSession obj) =>
        wallets.TonConnectCloseSession(input, obj);
}
