using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.enableBackup</summary>
internal sealed class EnableBackupHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestEnableBackup, Schema.IWalletState>
{
    protected override Task<Schema.IWalletState> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestEnableBackup obj) =>
        wallets.EnableBackup(input, obj);
}
