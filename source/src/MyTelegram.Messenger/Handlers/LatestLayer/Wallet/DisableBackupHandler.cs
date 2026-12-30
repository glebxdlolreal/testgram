using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.disableBackup</summary>
internal sealed class DisableBackupHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestDisableBackup, Schema.IWalletState>
{
    protected override Task<Schema.IWalletState> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestDisableBackup obj) =>
        wallets.DisableBackup(input, obj);
}
