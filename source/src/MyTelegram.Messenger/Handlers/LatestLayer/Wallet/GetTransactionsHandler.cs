using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.getTransactions</summary>
internal sealed class GetTransactionsHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestGetTransactions, Schema.Wallet.ITransactions>
{
    protected override Task<Schema.Wallet.ITransactions> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestGetTransactions obj) =>
        wallets.GetTransactions(input, obj);
}
