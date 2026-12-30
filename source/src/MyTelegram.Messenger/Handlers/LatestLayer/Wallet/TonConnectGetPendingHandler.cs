using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.tonConnectGetPending</summary>
internal sealed class TonConnectGetPendingHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestTonConnectGetPending, Schema.Wallet.ITonConnectPending>
{
    protected override Task<Schema.Wallet.ITonConnectPending> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestTonConnectGetPending obj) =>
        wallets.TonConnectGetPending(input, obj);
}
