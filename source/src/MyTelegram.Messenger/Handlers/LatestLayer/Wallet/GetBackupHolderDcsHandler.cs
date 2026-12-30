using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.getBackupHolderDcs</summary>
internal sealed class GetBackupHolderDcsHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestGetBackupHolderDcs, TVector<Schema.Wallet.IHolderDc>>
{
    protected override Task<TVector<Schema.Wallet.IHolderDc>> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestGetBackupHolderDcs obj) =>
        wallets.GetBackupHolderDcs(input, obj);
}
