using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.replaceWallet</summary>
internal sealed class ReplaceWalletHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestReplaceWallet, Schema.IWalletState>
{
    protected override Task<Schema.IWalletState> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestReplaceWallet obj) =>
        wallets.ReplaceWallet(input, obj);
}
