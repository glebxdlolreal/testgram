using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.getTransactionsByIDs</summary>
internal sealed class GetTransactionsByIDsHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestGetTransactionsByIDs, Schema.Wallet.ITransactions>
{
    protected override Task<Schema.Wallet.ITransactions> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestGetTransactionsByIDs obj) =>
        wallets.GetTransactionsByIDs(input, obj);
}
